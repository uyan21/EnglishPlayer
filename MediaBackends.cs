using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace EnglishPlayer;

/// <summary>What the cue logic needs from a player, whether it's a local file or a YouTube embed.</summary>
public interface IMediaBackend
{
    double Position { get; }
    double Duration { get; }
    bool IsPlaying { get; }
    void Play();
    void Pause();
    void Seek(double t);
    void SetRate(double r);
    void SetVolume(int percent, bool muted);
}

public sealed class LocalBackend(MediaElement me) : IMediaBackend
{
    bool _playing;
    public double Duration { get; set; }
    public double Position => me.Position.TotalSeconds;
    public bool IsPlaying => _playing;
    public void Play() { if (me.Source == null) return; me.Play(); _playing = true; }
    public void Pause() { me.Pause(); _playing = false; }
    public void Seek(double t) => me.Position = TimeSpan.FromSeconds(Math.Max(0, t));
    public void SetRate(double r) => me.SpeedRatio = r;
    public void SetVolume(int percent, bool muted) { me.Volume = Math.Clamp(percent, 0, 100) / 100.0; me.IsMuted = muted; }
    public void MarkPaused() => _playing = false;
}

/// <summary>YouTube IFrame Player API inside WebView2. The page reports time every 50 ms; between reports the
/// position is extrapolated so the sentence logic stays smooth.</summary>
public sealed class YouTubeBackend : IMediaBackend
{
    readonly WebView2 _wv;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    double _t, _stamp, _rate = 1, _seekTarget = -1, _seekUntil;
    int _state = -1;   // YT: -1 unstarted, 0 ended, 1 playing, 2 paused, 3 buffering, 5 cued

    public string VideoId { get; private set; } = "";
    public double Duration { get; private set; }
    public bool Ready { get; private set; }
    /// <summary>Volume / mute as the embedded player last reported them (-1 = not known yet).</summary>
    public int ReportedVolume { get; private set; } = -1;
    public bool ReportedMuted { get; private set; }
    public event Action? OnReady;
    public event Action<int>? OnError;
    public event Action? OnClick;
    public event Action<string, string>? OnKey;   // (key, code)
    public event Action? OnEnded;

    public YouTubeBackend(WebView2 wv) => _wv = wv;

    double Now => _clock.Elapsed.TotalSeconds;
    public bool IsPlaying => _state == 1 || _state == 3;
    public double Position => _state == 1 ? _t + (Now - _stamp) * _rate : _t;

    static bool _envReady;
    public static async Task EnsureEnvironmentAsync(WebView2 wv)
    {
        if (_envReady) return;
        await wv.EnsureCoreWebView2Async(await WebEnv.GetAsync());   // same profile as the YouTube login window
        if (Environment.GetEnvironmentVariable("EP_TEST_3PC") == "1") Setup3pcTest(wv.CoreWebView2);
        var web = Util.Dir(Util.LocalData, "web");
        File.WriteAllText(Path.Combine(web, "yt.html"), HostPage);
        wv.CoreWebView2.SetVirtualHostNameToFolderMapping("englishplayer.local", web, CoreWebView2HostResourceAccessKind.Allow);
        wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
        wv.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
        // 소리 키우기: runs in every frame of every page, but only does anything inside the youtube.com embed (see BoostScript)
        await wv.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(BoostScript);
        wv.CoreWebView2.FrameCreated += (_, fe) => TrackFrame(fe.Frame);
        _envReady = true;
    }

    public static Action<string>? DebugLog;

    // ---- 소리 키우기 (audio boost) ----
    // The player lives in a cross-origin youtube.com iframe, so the page cannot reach its <video>. The init script above runs
    // inside that frame; we keep the child frames and talk to it with CoreWebView2Frame.ExecuteScriptAsync.
    static readonly List<CoreWebView2Frame> _frames = [];
    static int _boostDb;
    static void TrackFrame(CoreWebView2Frame fr)
    {
        lock (_frames) _frames.Add(fr);
        fr.Destroyed += (_, _) => { lock (_frames) _frames.Remove(fr); };
        fr.NavigationCompleted += (_, _) => { try { _ = fr.ExecuteScriptAsync(BoostCall(_boostDb)); } catch { } };
    }
    static string BoostCall(int db) => $"window.__epBoost&&window.__epBoost.set({db})";
    /// <summary>0 = off, otherwise dB (6, 12, 18, 24 or 30). Applies live to the playing video and to every later one.</summary>
    public void SetBoost(int db)
    {
        _boostDb = Math.Clamp(db, 0, 30);
        CoreWebView2Frame[] fs; lock (_frames) fs = [.. _frames];
        foreach (var fr in fs) { try { _ = fr.ExecuteScriptAsync(BoostCall(_boostDb)); } catch { } }
    }
    /// <summary>State of the boost chain in each frame that has one (for the test copy).</summary>
    public async Task<string> BoostStateAsync()
    {
        CoreWebView2Frame[] fs; lock (_frames) fs = [.. _frames];
        var outp = new List<string>();
        foreach (var fr in fs) { try { var r = await fr.ExecuteScriptAsync("window.__epBoost?window.__epBoost.state():null"); if (r != "null") outp.Add(r); } catch { } }
        return "[" + string.Join(",", outp) + "]";
    }

    // The audio chain, shared by the page script and the offline loudness test (EP_TEST_BOOSTSIM).
    // video → gain (the dB step) → compressor (limiter) → makeup gain → waveshaper (ceiling, can never exceed 1.0)
    internal const string BoostCore = """
        const EP_STEPS={
          // hot steps (measured offline, speech at -22 dBFS RMS in: +12 → -9.5, +18 → ~-7.5, +24 → ~-5, +30 → ~-2.6 dBFS RMS out):
          // heavy limiting, then makeup gain brings the squashed signal back up to the ceiling
          18:{thr:-20,knee:6,att:0.001,rel:0.2,mk:1.85},
          24:{thr:-14,knee:6,att:0.001,rel:0.2,mk:2.0},
          30:{thr:-14,knee:6,att:0.001,rel:0.2,mk:4.0}};
        function epCurve(hard){
          const N=2049,c=new Float32Array(N),k=hard?0.85:0.8,w=hard?0.10:0.19;
          for(let i=0;i<N;i++){const x=i/(N-1)*2-1,a=Math.abs(x);c[i]=a<=k?x:Math.sign(x)*(k+w*Math.tanh((a-k)/w))}
          return c;
        }
        const EP_SOFT=epCurve(false),EP_HARD=epCurve(true);
        function epChain(ctx){
          const g=ctx.createGain(),c=ctx.createDynamicsCompressor(),m=ctx.createGain(),s=ctx.createWaveShaper();
          s.oversample='4x';g.connect(c);c.connect(m);m.connect(s);
          return {gain:g,comp:c,mk:m,shp:s};
        }
        function epApply(ch,ctx,db,instant){
          const t=ctx.currentTime,lin=Math.pow(10,db/20);
          if(instant)ch.gain.gain.value=lin;else ch.gain.gain.setTargetAtTime(lin,t,0.03);
          const h=EP_STEPS[db];
          // 0 dB: the limiter and the ceiling are a transparent pass-through
          ch.comp.threshold.value=db>0?(h?h.thr:-6):0;ch.comp.ratio.value=db>0?20:1;
          ch.comp.knee.value=h?h.knee:6;ch.comp.attack.value=h?h.att:0.003;ch.comp.release.value=h?h.rel:0.15;
          ch.mk.gain.value=h?h.mk:1;
          ch.shp.curve=db>0?(h?EP_HARD:EP_SOFT):null;
        }
        """;

    const string BoostScriptTpl = """
        (()=>{
        if(window===window.top||window.__epBoost||!/(^|\.)youtube(-nocookie)?\.com$/.test(location.hostname))return;
        /*CORE*/
        const B=window.__epBoost={db:0,ctx:null,ch:null,hooked:new WeakSet(),n:0,err:''};
        function ensure(){
          if(B.ctx)return true;
          try{
            const C=window.AudioContext||window.webkitAudioContext;B.ctx=new C({latencyHint:'playback'});
            B.ch=epChain(B.ctx);B.ch.shp.connect(B.ctx.destination);
            epApply(B.ch,B.ctx,B.db,true);
            return true;
          }catch(e){B.err=String(e);B.ctx=null;return false}
        }
        function hook(v){
          if(B.hooked.has(v))return;
          if(!ensure())return;
          // a media element routed into a suspended context is silent: wait until it runs (the next scan retries)
          if(B.ctx.state!=='running'){B.ctx.resume().catch(()=>{});return}
          try{const src=B.ctx.createMediaElementSource(v);src.connect(B.ch.gain);B.hooked.add(v);B.n++}catch(e){B.err=String(e)}
        }
        function scan(){
          if(B.db<=0&&!B.ctx)return;   // never touch the audio path until the boost has been turned on once
          for(const v of document.querySelectorAll('video'))hook(v);
          if(B.ctx&&B.ctx.state!=='running')B.ctx.resume().catch(()=>{});
        }
        B.set=db=>{B.db=db;scan();if(B.ctx)epApply(B.ch,B.ctx,db,false)};
        B.state=()=>({host:location.host,db:B.db,ctx:B.ctx?B.ctx.state:'none',gain:B.ch?+B.ch.gain.gain.value.toFixed(3):null,
          ratio:B.ch?B.ch.comp.ratio.value:null,thr:B.ch?B.ch.comp.threshold.value:null,mk:B.ch?B.ch.mk.gain.value:null,shp:B.ch&&B.ch.shp.curve?1:0,
          hooked:B.n,videos:document.querySelectorAll('video').length,err:B.err});
        setInterval(scan,500);
        document.addEventListener('playing',scan,true);
        })();
        """;
    static readonly string BoostScript = BoostScriptTpl.Replace("/*CORE*/", BoostCore);

    /// <summary>Env-gated check that the youtube.com iframe inside englishplayer.local can see youtube.com cookies
    /// (third-party cookies allowed) — otherwise a YouTube sign-in would not reach the embedded player.</summary>
    static void Setup3pcTest(CoreWebView2 core)
    {
        var ck = core.CookieManager.CreateCookie("EP_3PC_TEST", "1", ".youtube.com", "/");
        ck.IsSecure = true; ck.SameSite = CoreWebView2CookieSameSiteKind.None;
        core.CookieManager.AddOrUpdateCookie(ck);
        core.FrameCreated += (_, fe) =>
        {
            var fr = fe.Frame;
            fr.NavigationCompleted += async (_, _) =>
            {
                try
                {
                    var r = await fr.ExecuteScriptAsync("location.host + ' sees test cookie: ' + document.cookie.includes('EP_3PC_TEST') + ' cookies=' + document.cookie.split(';').length");
                    DebugLog?.Invoke("3pc-test: frame " + r);
                    if (!r.Contains("youtube.com")) return;   // about:blank etc. — wait for the player frame
                    var have = await core.CookieManager.GetCookiesAsync("https://www.youtube.com");
                    DebugLog?.Invoke("3pc-test: cookie store has test cookie: " + have.Any(c => c.Name == "EP_3PC_TEST") + ", youtube cookies: " + have.Count + ", tracking prevention: " + core.Profile.PreferredTrackingPreventionLevel);
                    var sa = await fr.ExecuteScriptAsync("document.hasStorageAccess ? 'hasStorageAccess-api' : 'no-api'");
                    DebugLog?.Invoke("3pc-test: " + sa);
                }
                catch (Exception ex) { DebugLog?.Invoke("3pc-test: " + ex.Message); }
                core.CookieManager.DeleteCookie(ck);
            };
        };
    }

    int _loadSeq;   // each load's page tags its messages with this, so the previous page's last ones are ignored (also when reopening the same video)
    public async Task LoadAsync(string videoId, double startAt)
    {
        await EnsureEnvironmentAsync(_wv);
        _wv.CoreWebView2.WebMessageReceived -= OnMessage;
        _wv.CoreWebView2.WebMessageReceived += OnMessage;
        VideoId = videoId; Ready = false; _state = -1; _t = startAt; _stamp = Now; Duration = 0; _seekTarget = -1;
        var start = ((int)Math.Max(0, startAt)).ToString();
        _wv.CoreWebView2.Navigate($"https://englishplayer.local/yt.html?v={Uri.EscapeDataString(videoId)}&t={start}&n={++_loadSeq}");
    }

    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonNode? m;
        try { m = JsonNode.Parse(e.WebMessageAsJson); } catch { return; }
        // the last video's page keeps posting until the new one replaces it: its position or "ended" must not count for the new video
        if (m?["n"] is { } mn && mn.GetValue<int>() != _loadSeq) return;
        switch (m?["type"]?.ToString())
        {
            case "t":
                double t = m["t"]!.GetValue<double>();
                // right after a seek the page may still report the old position: ignore those
                if (_seekTarget >= 0 && Now < _seekUntil && Math.Abs(t - _seekTarget) > 1.0) break;
                _seekTarget = -1;
                _t = t; _stamp = Now;
                _state = m["s"]!.GetValue<int>();
                _rate = m["r"]?.GetValue<double>() ?? 1;
                Duration = m["d"]?.GetValue<double>() ?? Duration;
                if (m["v"] is { } v) { ReportedVolume = (int)v.GetValue<double>(); ReportedMuted = m["m"]?.GetValue<bool>() ?? false; }
                break;
            case "ready":
                Ready = true; Duration = m["d"]?.GetValue<double>() ?? 0;
                OnReady?.Invoke();
                break;
            case "state":
                _state = m["s"]!.GetValue<int>();
                if (_state == 0) OnEnded?.Invoke();
                break;
            case "error": OnError?.Invoke(m["code"]!.GetValue<int>()); break;
            case "click": OnClick?.Invoke(); break;
            case "key": OnKey?.Invoke(m["key"]?.ToString() ?? "", m["code"]?.ToString() ?? ""); break;
        }
    }

    void Js(string code) { if (_wv.CoreWebView2 != null) _ = _wv.CoreWebView2.ExecuteScriptAsync(code); }

    public void Play() { Js("ep.play()"); _stamp = Now; _state = 1; }
    public void Pause() { _t = Position; _stamp = Now; _state = 2; Js("ep.pause()"); }
    public void Seek(double t)
    {
        t = Math.Max(0, t);
        _t = t; _stamp = Now; _seekTarget = t; _seekUntil = Now + 1.5;
        Js($"ep.seek({t.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
    }
    /// <summary>Move to t and stay paused (seekTo alone starts a cued video).</summary>
    public void SeekPaused(double t)
    {
        t = Math.Max(0, t);
        _t = t; _stamp = Now; _seekTarget = t; _seekUntil = Now + 1.5; _state = 2;
        Js($"ep.seekPaused({t.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
    }
    public void SetRate(double r) { _t = Position; _stamp = Now; _rate = r; Js($"ep.rate({r.ToString(System.Globalization.CultureInfo.InvariantCulture)})"); }
    /// <summary>The IFrame player keeps its own volume per load: call again once it is ready.</summary>
    public void SetVolume(int percent, bool muted) => Js($"ep.vol({Math.Clamp(percent, 0, 100)},{(muted ? "true" : "false")})");
    public void Stop() { ++_loadSeq; if (_wv.CoreWebView2 != null) _wv.CoreWebView2.Navigate("about:blank"); _state = -1; Ready = false; }   // the old page's last messages no longer count

    // The shield div keeps focus and clicks out of the cross-origin iframe, so our keys keep working.
    const string HostPage = """
        <!doctype html><html><head><meta charset="utf-8">
        <meta name="referrer" content="strict-origin-when-cross-origin">
        <style>html,body{margin:0;height:100%;background:#000;overflow:hidden}
        #p{position:absolute;inset:0;width:100%;height:100%}#shield{position:absolute;inset:0;cursor:pointer}</style></head>
        <body><div id="p"></div><div id="shield" tabindex="0"></div>
        <script>
        const q=new URLSearchParams(location.search);const id=q.get('v');const start=parseInt(q.get('t')||'0');
        const n=parseInt(q.get('n')||'0');const post=m=>{m.n=n;window.chrome.webview.postMessage(m)};
        let player=null;
        const s=document.createElement('script');s.src='https://www.youtube.com/iframe_api';document.head.appendChild(s);
        function onYouTubeIframeAPIReady(){
          player=new YT.Player('p',{videoId:id,width:'100%',height:'100%',
            playerVars:{autoplay:0,controls:0,disablekb:1,fs:0,rel:0,iv_load_policy:3,cc_load_policy:0,playsinline:1,start:start,origin:location.origin},
            events:{
              onReady:()=>{hideCc();post({type:'ready',d:player.getDuration()});
                setInterval(()=>{try{post({type:'t',t:player.getCurrentTime(),d:player.getDuration(),s:player.getPlayerState(),r:player.getPlaybackRate(),v:player.getVolume(),m:player.isMuted()})}catch(e){}},50);},
              onStateChange:e=>{if(e.data===1)hideCc();post({type:'state',s:e.data})},
              onError:e=>post({type:'error',code:e.data})}});
        }
        function hideCc(){try{player.unloadModule('captions');player.unloadModule('cc')}catch(e){}}
        window.ep={play:()=>player&&player.playVideo(),pause:()=>player&&player.pauseVideo(),
          seek:t=>player&&player.seekTo(t,true),seekPaused:t=>{if(player){player.seekTo(t,true);player.pauseVideo()}},rate:r=>player&&player.setPlaybackRate(r),
          vol:(v,m)=>{if(player){player.setVolume(v);if(m)player.mute();else player.unMute()}}};
        const sh=document.getElementById('shield');
        sh.addEventListener('click',()=>{sh.focus();post({type:'click'})});
        document.addEventListener('keydown',e=>{if(e.ctrlKey||e.altKey||e.metaKey)return;post({type:'key',key:e.key,code:e.code});e.preventDefault();});
        window.addEventListener('load',()=>sh.focus());
        </script></body></html>
        """;
}
