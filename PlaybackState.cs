namespace EnglishPlayer;

/// <summary>
/// What is playing and how it repeats, in one place: the video and its subtitle lines, the line on screen,
/// 한 문장 반복 / 문장마다 멈춤 / 구간 반복, the list it is played from, and which open is the latest.
/// The repeat mode itself is a setting (kept in AppSettings, which can be reloaded); it is read through here.
/// </summary>
public sealed class PlaybackState
{
    readonly Func<AppSettings> _settings;
    public PlaybackState(Func<AppSettings> settings) => _settings = settings;

    // ---- the video on screen ----
    /// <summary>YouTube id of the video on screen (null for a local file).</summary>
    public string? YtId;
    /// <summary>Its subtitle lines.</summary>
    public List<Cue> Cues = new();
    /// <summary>The line on screen, and the line a jump is heading for (-1 = none).</summary>
    public int Cur = -1, Target = -1;

    // ---- repeating ----
    /// <summary>한 문장 반복 and 문장마다 멈춤.</summary>
    public bool Loop, StopEach;
    /// <summary>구간 반복: sentence indexes; A set and B not yet = waiting for the second press.</summary>
    public int AbA = -1, AbB = -1;
    public bool AbOn => AbA >= 0 && AbB >= 0 && AbA < Cues.Count;
    /// <summary>0 반복 끔, 1 연속 재생, 2 영상 반복, 3 목록 반복 (stored in settings).</summary>
    public int RepeatMode { get => _settings().RepeatMode; set => _settings().RepeatMode = value; }

    // ---- the list it is played from ----
    /// <summary>Playlist (or library section) id the video on screen is played from.</summary>
    public string? PlCtx;
    /// <summary>A library section (course, list, channel, files): its order, kept in memory.</summary>
    public PlayCtx? CtxOverride;

    // ---- opening ----
    /// <summary>Counts opens; an open that is no longer the latest stops.</summary>
    public int PlSeq;
    /// <summary>Set by NextVideo for the open it starts: true = play, false = open paused.</summary>
    public bool? Next;
    /// <summary>That open must start playing even if the player still reports the last video's position.</summary>
    public bool PlayNext;

    /// <summary>The index dir (+1/-1) away from i in a list of count items; -1 when there is none.
    /// wrap: past either end goes round to the other.</summary>
    public static int Step(int i, int count, int dir, bool wrap)
    {
        int n = i + dir;
        if (n < 0 || n >= count) { if (!wrap) return -1; n = (n + count) % count; }
        return n;
    }

    /// <summary>Whether the previous (dir -1) / next (+1) video button can be used; i = the video's place in c (-1 = not in it).</summary>
    public static bool CanStep(PlayCtx? c, int i, int dir, bool wrap) =>
        dir < 0
            ? c != null && i >= 0 && (i > 0 || wrap && c.Items.Count > 1)
            : c != null && i >= 0 && (i < c.Items.Count - 1 || wrap && c.Items.Count > 1);
}
