using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common.Logging;
using Core.Common.Utils;

namespace AntigravityManager.App.ViewModels;

public sealed record LogRowVm(string TimeText, string LevelText, string LevelKind, string Message)
{
    public static LogRowVm From(AppLogEntry e) => new(
        e.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff"),
        e.Level switch
        {
            AppLogLevel.Error => "ERR",
            AppLogLevel.Warning => "WRN",
            AppLogLevel.Debug => "DBG",
            _ => "INF",
        },
        e.Level switch
        {
            AppLogLevel.Error => "error",
            AppLogLevel.Warning => "warning",
            AppLogLevel.Debug => "muted",
            _ => "info",
        },
        e.Message);
}

public partial class LogsViewModel : ObservableObject, IDisposable
{
    private const int MaxVisibleEntries = 1000;
    private readonly List<AppLogEntry> _allEntries = new();
    private bool _disposed;

    [ObservableProperty] private string _levelFilter = "all"; // all | info | warn | error
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private string _retentionBadgeText = "保留 30 天";
    [ObservableProperty] private OptionVm? _selectedAccountFilter;
    [ObservableProperty] private ObservableCollection<LogRowVm> _filteredEntries = new();

    public ObservableCollection<OptionVm> AccountFilters { get; } = [new("", "全部账号")];

    public event Action<string>? Toast;

    public LogsViewModel()
    {
        foreach (var e in AppLog.Snapshot.TakeLast(MaxVisibleEntries))
            _allEntries.Add(e);
        SelectedAccountFilter = AccountFilters[0];
        RefreshMetadata();
        RebuildFiltered();
        AppLog.EntryAdded += OnLogEntryAdded;
        AppServices.ConfigSaved += OnConfigSaved;
    }

    partial void OnLevelFilterChanged(string value) => RebuildFiltered();
    partial void OnSearchTextChanged(string value) => RebuildFiltered();
    partial void OnSelectedAccountFilterChanged(OptionVm? value) => RebuildFiltered();

    private void OnConfigSaved()
    {
        if (_disposed) return;
        Application.Current?.Dispatcher.BeginInvoke(RefreshMetadata);
    }

    public void RefreshMetadata()
    {
        int days = AppServices.Config?.General?.EffectiveDataRetentionDays ?? AppLog.RetentionDays;
        RetentionBadgeText = $"日志保留 {days} 天";
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var acc in AppServices.AccountStore?.ListAll() ?? [])
                if (!string.IsNullOrWhiteSpace(acc.Email)) emails.Add(acc.Email.Trim());
        }
        catch { /* ignore */ }
        foreach (var entry in _allEntries)
            if (!string.IsNullOrWhiteSpace(entry.Account)) emails.Add(entry.Account!);

        var desired = new List<OptionVm> { new("", "全部账号") };
        foreach (var email in emails.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
            desired.Add(new OptionVm(email.ToLowerInvariant(), email));

        if (!desired.Select(d => d.Value).SequenceEqual(AccountFilters.Select(a => a.Value)))
        {
            string currentKey = SelectedAccountFilter?.Value ?? "";
            AccountFilters.Clear();
            foreach (var opt in desired) AccountFilters.Add(opt);
            SelectedAccountFilter = AccountFilters.FirstOrDefault(a => a.Value == currentKey) ?? AccountFilters[0];
        }
    }

    [RelayCommand]
    private void SetLevel(string level) => LevelFilter = level;

    [RelayCommand]
    private void ClearView()
    {
        _allEntries.Clear();
        RebuildFiltered();
        Toast?.Invoke("已清空当前日志视图（本地日志文件保留）");
    }

    [RelayCommand]
    private void CopyFiltered()
    {
        try
        {
            var text = string.Join(Environment.NewLine,
                FilteredEntries.Select(e => $"[{e.TimeText} {e.LevelText}] {e.Message}"));
            Clipboard.SetText(text);
            Toast?.Invoke($"已复制 {FilteredEntries.Count} 条日志到剪贴板");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"复制失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDirectory);
            Process.Start(new ProcessStartInfo { FileName = AppPaths.LogsDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"打开日志目录失败：{ex.Message}");
        }
    }

    private void OnLogEntryAdded(AppLogEntry entry)
    {
        if (_disposed) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _allEntries.Add(entry);
            if (_allEntries.Count > MaxVisibleEntries)
                _allEntries.RemoveAt(0);
            TotalCount = _allEntries.Count;

            if (!string.IsNullOrWhiteSpace(entry.Account)
            && !AccountFilters.Any(a => string.Equals(a.Value, entry.Account, StringComparison.OrdinalIgnoreCase)))
        {
            AccountFilters.Add(new OptionVm(entry.Account.ToLowerInvariant(), entry.Account));
        }
        if (MatchesFilter(entry))
            {
                FilteredEntries.Insert(0, LogRowVm.From(entry));
                if (FilteredEntries.Count > MaxVisibleEntries)
                    FilteredEntries.RemoveAt(FilteredEntries.Count - 1);
            }
        });
    }

    private bool MatchesFilter(AppLogEntry e)
    {
        bool levelOk = LevelFilter switch
        {
            "info" => e.Level == AppLogLevel.Info,
            "warn" => e.Level == AppLogLevel.Warning,
            "error" => e.Level == AppLogLevel.Error,
            _ => true,
        };
        if (!levelOk) return false;
        var acc = SelectedAccountFilter?.Value;
        if (!string.IsNullOrEmpty(acc))
        {
            bool accOk = string.Equals(e.Account, acc, StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains(acc, StringComparison.OrdinalIgnoreCase);
            if (!accOk) return false;
        }
        var q = SearchText?.Trim();
        if (!string.IsNullOrEmpty(q) && !e.Message.Contains(q, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private void RebuildFiltered()
    {
        TotalCount = _allEntries.Count;
        var rows = _allEntries
            .Where(MatchesFilter)
            .Reverse()
            .Select(LogRowVm.From)
            .ToList();
        FilteredEntries = new ObservableCollection<LogRowVm>(rows);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppLog.EntryAdded -= OnLogEntryAdded;
        AppServices.ConfigSaved -= OnConfigSaved;
    }
}
