using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace EnglishPlayer;

/// <summary>An ordered set a video is played from (stored playlist, 내 목록, course, channel, files): items are YouTube ids or file paths.</summary>
public sealed record PlayCtx(string Id, string Label, List<string> Items)
{
    public static bool IsPath(string s) => s.Contains('\\') || s.Contains('/') || s.Contains(':');
    public int IndexOf(string item) => Items.FindIndex(x => string.Equals(x, item, IsPath(item) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
}

// ---------- built-in courses (assets/courses.json) ----------
public sealed class CourseVideo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("duration")] public double Duration { get; set; }
}
public sealed class CourseStep
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("tip")] public string Tip { get; set; } = "";
    /// <summary>A step without fixed videos that points at the user's own playlists.</summary>
    [JsonPropertyName("myPlaylists")] public bool MyPlaylists { get; set; }
    [JsonPropertyName("videos")] public List<CourseVideo> Videos { get; set; } = new();
}
public sealed class Course
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("steps")] public List<CourseStep> Steps { get; set; } = new();
    public IEnumerable<CourseVideo> Videos => Steps.SelectMany(s => s.Videos);
}
public static class Courses
{
    static List<Course>? _all;
    public static List<Course> All
    {
        get
        {
            if (_all != null) return _all;
            try
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("courses.json");
                _all = s == null ? new() : JsonSerializer.Deserialize<List<Course>>(s) ?? new();
            }
            catch { _all = new(); }
            return _all;
        }
    }
}

// ---------- what the library shows ----------
/// <summary>A translated video (or a course / list video that may not be translated yet).</summary>
public sealed class LibVideo
{
    public string Item = "";            // YouTube id or file path
    public bool IsFile;
    public string Title = "";
    public string Channel = "";
    public double Duration;
    public DateTime Added;              // when its translation was finished (UTC)
    public bool Translated;
    public HistoryEntry? H;
    public double Percent => H == null ? 0 : H.Duration > 0 ? H.Percent : Duration > 0 ? Math.Min(100, H.MaxPos / Duration * 100) : 0;
    public bool Watched => Percent >= 90;
    public DateTime LastWatched => H?.LastWatched ?? default;
}

public static class LibraryData
{
    /// <summary>meta.json per translated video, re-read only when its ko.srt changes (the library opens fast the second time).</summary>
    static readonly Dictionary<string, (VideoMeta? M, DateTime Ko)> MetaCache = new();

    /// <summary>Every finished translation (YouTube cache folders with ko.srt, local files with a .ko.srt beside them), with watch progress. Off the UI thread.</summary>
    public static (Dictionary<string, LibVideo> yt, List<LibVideo> files) Scan()
    {
        var hist = HistoryStore.Load();
        var byId = new Dictionary<string, HistoryEntry>();
        foreach (var h in hist) if (h.VideoId != null) byId.TryAdd(h.VideoId, h);
        var yt = new Dictionary<string, LibVideo>();
        var root = Path.Combine(Util.LocalData, "yt");
        if (Directory.Exists(root))
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var ko = Path.Combine(dir, "ko.srt");
                var koTime = File.GetLastWriteTimeUtc(ko);   // 1601 when missing: one call instead of Exists + time
                if (koTime.Year < 2000)
                {
                    try { if (Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddMinutes(-10) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }   // old empty leftovers (1.3.0 made them on reads); new ones may be a download starting
                    continue;
                }
                var id = Path.GetFileName(dir);
                VideoMeta? m;
                lock (MetaCache)
                    if (MetaCache.TryGetValue(id, out var c) && c.Ko == koTime) m = c.M;
                    else { m = YouTube.LoadMeta(id); MetaCache[id] = (m, koTime); }
                byId.TryGetValue(id, out var h);
                yt[id] = new LibVideo
                {
                    Item = id, Translated = true, H = h, Added = koTime,
                    Title = m?.Title is { Length: > 0 } t ? t : h?.Title is { Length: > 0 } ht ? ht : id,
                    Channel = m?.Channel ?? "", Duration = m?.Duration > 0 ? m.Duration : h?.Duration ?? 0,
                };
            }
        var files = new List<LibVideo>();
        foreach (var h in hist.Where(h => h.Kind == "file"))
        {
            try
            {
                var stem = Path.Combine(Path.GetDirectoryName(h.Source)!, Path.GetFileNameWithoutExtension(h.Source));
                if (!File.Exists(h.Source) || !File.Exists(stem + ".ko.srt")) continue;
                files.Add(new LibVideo { Item = h.Source, IsFile = true, Translated = true, H = h, Title = h.Title.Length > 0 ? h.Title : Path.GetFileNameWithoutExtension(h.Source),
                    Duration = h.Duration, Added = File.GetLastWriteTimeUtc(stem + ".ko.srt") });
            }
            catch { }
        }
        return (yt, files);
    }

    /// <summary>A video that isn't in the scan (course or 내 목록 item not translated yet).</summary>
    public static LibVideo Missing(string id, string title, double dur, string channel)
    {
        var h = HistoryStore.Find("yt:" + id);
        var m = YouTube.LoadMeta(id);
        return new LibVideo { Item = id, H = h, Title = m?.Title is { Length: > 0 } t ? t : title.Length > 0 ? title : h?.Title ?? id, Duration = m?.Duration > 0 ? m.Duration : dur > 0 ? dur : h?.Duration ?? 0, Channel = m?.Channel is { Length: > 0 } c ? c : channel };
    }
}

// ---------- rows of the library list (one flat, virtualized list) ----------
public abstract class LibRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed(string p = "") => PropertyChanged?.Invoke(this, new(p));
    public int Level { get; set; }
    public Thickness Indent => new(Level * 22, 0, 0, 0);
}

/// <summary>학습 코스 / 내 목록 / 재생목록 / 채널별 / 내 파일.</summary>
public sealed class SectionRow : LibRow
{
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    public string Sub { get; set; } = "";
    bool _exp;
    public bool Expanded { get => _exp; set { _exp = value; Changed(nameof(Arrow)); } }
    public string Arrow => Expanded ? "▾" : "▸";
    public List<LibRow> Children { get; } = new();
}

/// <summary>A course, a 내 목록, a YouTube playlist or a channel.</summary>
public sealed class GroupRow : LibRow
{
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    public string Sub { get; set; } = "";
    public string Badge { get; set; } = "";
    public Visibility BadgeVisible => Badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    bool _exp;
    public bool Expanded { get => _exp; set { _exp = value; Changed(nameof(Arrow)); } }
    public string Arrow => Expanded ? "▾" : "▸";
    public string? ListId { get; init; }   // 내 목록
    public bool IsCourse { get; init; }
    public List<LibRow> Children { get; } = new();
}

/// <summary>A course step: title, one-line tip and [번역] for its videos that aren't translated yet.</summary>
public sealed class StepRow : LibRow
{
    public string Title { get; init; } = "";
    public string Tip { get; init; } = "";
    public List<string> Pending { get; init; } = new();
    public Visibility TranslateVisible => Pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string TranslateText => $"번역 ({Pending.Count})";
}

/// <summary>A link from the course's last step to one of the user's playlists.</summary>
public sealed class LinkRow : LibRow
{
    public string Title { get; init; } = "";
    public string Sub { get; init; } = "";
    public string TargetKey { get; init; } = "";
}

public sealed class VideoRow : LibRow
{
    public required LibVideo V { get; init; }
    public required PlayCtx Ctx { get; init; }
    public string? ListId { get; init; }   // child of a 내 목록: ▲ ▼ 빼기
    public bool InCourse { get; init; }
    public bool IsNext { get; set; }
    public string Title => V.Title;
    public string Sub
    {
        get
        {
            var parts = new List<string>();
            if (V.Channel.Length > 0) parts.Add(V.Channel);
            if (V.IsFile) parts.Add("파일");
            if (V.Duration > 0) parts.Add(Util.Fmt(V.Duration));
            if (V.LastWatched != default) parts.Add(V.LastWatched.ToLocalTime().ToString("yyyy-MM-dd") + " 시청");
            return string.Join("  ·  ", parts);
        }
    }
    public double Percent => V.Percent;
    public Visibility BarVisible => V.H != null && Percent > 0 && !V.Watched ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckVisible => V.Watched ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SpacerVisible => V.Watched ? Visibility.Collapsed : Visibility.Visible;
    public string Key => Ctx.Id + "|" + V.Item;
    string _status = "";
    public string Status { get => _status; set { _status = value; Changed(nameof(Status)); Changed(nameof(StatusVisible)); } }
    public Visibility StatusVisible => _status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NextVisible => IsNext ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MoveVisible => ListId != null ? Visibility.Visible : Visibility.Collapsed;
}
