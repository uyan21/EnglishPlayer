using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EnglishPlayer;

/// <summary>MainWindow, part: remaining engine usage and Claude API spend in the top line, and the model box.</summary>
public partial class MainWindow
{
    // ---- remaining subscription usage (Claude Code backend only) ----
    /// <summary>Label for the engine selected in the model box: cached value at once, then refreshed in the background.</summary>
    Task RefreshUsageAsync(bool force = false)
    {
        ApplyUsage(_settings.Backend, Engines.Cached(_settings.Backend));
        return FetchUsageForAsync(_settings.Backend, force);
    }

    async Task FetchUsageForAsync(string be, bool force)
    {
        if (be == "api") { if (be == _settings.Backend) ShowApiCost(); return; }
        if (!_settings.ShowsUsage && be == _settings.Backend) { ApplyUsage(be, null); return; }
        var u = await Engines.UsageAsync(be, force);
        ApplyUsage(be, u);
    }

    void ApplyUsage(string be, EngineUsage? u)
    {
        if (be != _settings.Backend) return;   // another engine is selected now
        if (be == "api") { ShowApiCost(); return; }
        if (!_settings.ShowsUsage || u == null) { UsageText.Visibility = Visibility.Collapsed; return; }
        var now = DateTimeOffset.Now;
        UsageText.Text = u.Compact(now);
        UsageText.Foreground = u.MinLeft < 5 ? Brushes.IndianRed : u.MinLeft < 20 ? Brushes.Orange : (Brush)FindResource("Dim");
        UsageText.ToolTip = u.Full(now).Replace(" / ", "\n") + (string.IsNullOrEmpty(u.Tip) ? "" : "\n\n" + u.Tip);
        UsageText.Visibility = Visibility.Visible;
    }

    /// <summary>Claude API: "API 사용 $1.23 · 남음 약 $98.77", counted here from each reply (the key can't read the balance).</summary>
    void ShowApiCost()
    {
        _costShown = DateTime.UtcNow;
        if (_settings.Backend != "api" || ApiCost.Current() is not { } t) { if (_settings.Backend == "api") UsageText.Visibility = Visibility.Collapsed; return; }
        UsageText.Text = ApiCost.Line(t, _settings.ApiCredit);
        double left = _settings.ApiCredit is { } c ? c - t.Usd : double.MaxValue;
        UsageText.Foreground = left < 1 ? Brushes.IndianRed : left < 5 ? Brushes.Orange : (Brush)FindResource("Dim");
        UsageText.ToolTip = $"이 PC에서 API로 쓴 금액 (앱 계산, {t.Calls}번 호출{(t.Approx ? ", 값표에 없는 모델은 Sonnet 값으로 셈" : "")})\n정확한 잔액은 콘솔 기준이에요 (설정 > 콘솔에서 잔액 확인)";
        UsageText.Visibility = Visibility.Visible;
    }
    DateTime _costShown;
    bool _costPending;
    /// <summary>Spend was added: refresh the line now, or once 5 s after the last refresh (background jobs call often).</summary>
    void OnApiCost() => Dispatcher.BeginInvoke(async () =>
    {
        if (_costPending) return;
        var wait = _costShown.AddSeconds(5) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) { _costPending = true; await Task.Delay(wait); _costPending = false; }
        ShowApiCost();
    });

    bool _fillingModels;
    /// <summary>All usable engines' models in one list: "Claude · Opus 5.5", "Antigravity · …", "Codex · …" (API only with a key).</summary>
    void FillModelBox()
    {
        _fillingModels = true;
        var list = new List<EngineModel>();
        foreach (var be in Engines.Order)
            if (Engines.Usable(be) || _settings.Backend == be)
                list.AddRange(AppSettings.ModelsFor(be).Select(m => new EngineModel(be, m)));
        ModelBox.ItemsSource = list;
        ModelBox.SelectedItem = list.FirstOrDefault(e => e.Backend == _settings.Backend && e.Model.Key == _settings.CurrentModelKey)
                                ?? list.FirstOrDefault(e => e.Backend == _settings.Backend);
        _fillingModels = false;
    }

    /// <summary>
    /// Check the selected engine's sign-in and quota and refresh the list (the others keep what 설정 last found: their CLIs
    /// are only started when 설정 is open or the user picks them).
    /// </summary>
    async Task RefreshEnginesAsync(bool force = false)
    {
        var be = _settings.Backend;
        var usage = FetchUsageForAsync(be, force);   // runs alongside the login check
        await Engines.RefreshAsync(be, force);
        if (!ModelBox.IsDropDownOpen) FillModelBox();
        await usage;
        var lines = Engines.Order.Where(b => b != "api" && Engines.Usable(b)).Select(b => Engines.Cached(b)?.Text).Where(t => t != null);
        ModelBox.ToolTip = lines.Any() ? string.Join("\n", lines) : null;
    }
    void ModelBox_DropDownOpened(object? s, EventArgs e) => _ = RefreshEnginesAsync();
    /// <summary>Settings: a login finished, refill the model list (engine checks already refreshed).</summary>
    public void EnginesChanged() { if (!ModelBox.IsDropDownOpen) FillModelBox(); }
    void ModelBox_DropDownClosed(object? s, EventArgs e) => FillModelBox();
    void ModelBox_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_fillingModels) return;
        if (ModelBox.SelectedItem is EngineModel em && (em.Backend != _settings.Backend || em.Model.Key != _settings.CurrentModelKey))
        {
            bool engineChanged = em.Backend != _settings.Backend;
            _settings.Backend = em.Backend;
            _settings.CurrentModelKey = em.Model.Key;
            _settings.Save();
            SetStatus($"번역 모델: {em}");
            if (engineChanged) _ = RefreshUsageAsync(force: true);
        }
    }
}
