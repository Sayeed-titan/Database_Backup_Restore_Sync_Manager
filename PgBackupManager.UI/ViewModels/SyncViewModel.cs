using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PgBackupManager.Core.Models;
using PgBackupManager.Core.Services;
using PgBackupManager.UI.Services;
using PgBackupManager.UI.Views;

namespace PgBackupManager.UI.ViewModels;

public partial class SyncCheckItem : ObservableObject
{
    public string Name { get; init; } = "";
    public string Label { get; init; } = "";
    [ObservableProperty] private bool _isChecked = true;
}

// A searchable list of names to tick. Searching only hides rows: a hidden row
// that is ticked still gets synced, which is why Summary counts all of them.
public partial class SyncCheckList : ObservableObject
{
    private readonly List<SyncCheckItem> _items = new();
    private readonly HashSet<string> _unticked = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _noneMessage;
    private string _message = "Load schemas to fill this list.";
    private bool _bulk;

    public string Title { get; }
    public string SearchHint { get; }
    public ICollectionView View { get; }
    [ObservableProperty] private string _search = "";

    public SyncCheckList(string title, string searchHint, string noneMessage)
    {
        Title = title;
        SearchHint = searchHint;
        _noneMessage = noneMessage;
        View = new ListCollectionView(_items) { Filter = o => SearchText.Matches(BeforeArgs(((SyncCheckItem)o).Name), BeforeArgs(Search)) };
    }

    public IEnumerable<string> Ticked => _items.Where(i => i.IsChecked).Select(i => i.Name);
    public string Summary => _items.Count == 0 ? "" : $"{_items.Count(i => i.IsChecked)}/{_items.Count} ticked";
    public string EmptyText => _items.Count == 0 ? _message : View.IsEmpty ? "No matches." : "";
    public string AllText => string.IsNullOrWhiteSpace(Search) ? "ALL" : "ALL SHOWN";
    public string NoneText => string.IsNullOrWhiteSpace(Search) ? "NONE" : "NONE SHOWN";

    // Search by routine name, not by its parameters: "batch" would otherwise
    // match every function that takes a p_batch_no.
    private static string BeforeArgs(string s) => s.Split('(')[0];

    // Unticked names are remembered, so reloading doesn't silently tick them again.
    public void Clear(string message)
    {
        foreach (var i in _items)
            if (i.IsChecked) _unticked.Remove(i.Name); else _unticked.Add(i.Name);
        _items.Clear();
        _message = message;
        View.Refresh();
        UpdateLabels();
    }

    public void Fill(IEnumerable<string> names)
    {
        Clear(_noneMessage);
        foreach (var name in names)
        {
            var item = new SyncCheckItem { Name = name, IsChecked = !_unticked.Contains(name) };
            item.PropertyChanged += (_, _) => { if (!_bulk) OnPropertyChanged(nameof(Summary)); };
            _items.Add(item);
        }
        View.Refresh();
        UpdateLabels();
    }

    partial void OnSearchChanged(string value)
    {
        View.Refresh();
        UpdateLabels();
    }

    [RelayCommand] private void SelectAll() => TickShown(true);
    [RelayCommand] private void SelectNone() => TickShown(false);

    private void TickShown(bool ticked)
    {
        _bulk = true;
        foreach (var i in View.Cast<SyncCheckItem>().ToList()) i.IsChecked = ticked;
        _bulk = false;
        UpdateLabels();
    }

    private void UpdateLabels()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(AllText));
        OnPropertyChanged(nameof(NoneText));
    }
}

public partial class SyncViewModel : ObservableObject
{
    private readonly ProfileStore _profileStore = new();
    private readonly SettingsStore _settingsStore = new();
    private CancellationTokenSource? _cts;

    public ObservableCollection<ConnectionProfile> Profiles { get; } = new();
    [ObservableProperty] private ConnectionProfile? _sourceProfile;
    [ObservableProperty] private ConnectionProfile? _targetProfile;

    public ObservableCollection<string> SourceSchemas { get; } = new();
    public ObservableCollection<string> TargetSchemas { get; } = new();
    [ObservableProperty] private string? _sourceSchema;
    [ObservableProperty] private string? _targetSchema;

    public SyncCheckList Tables { get; } = new("TABLES", "Search tables…", "This schema has no tables.");
    public SyncCheckList Routines { get; } = new("FUNCTIONS & PROCEDURES", "Search functions & procedures…", "This schema has no functions or procedures.");

    // Whose schemas are listed right now (null until the first load), so that
    // picking another profile refreshes everything below it.
    private Guid? _listedSourceId, _listedTargetId;
    private int _schemaLoad, _objectLoad;   // a newer load makes a slower, older one give up
    private bool _fillingSchemas;

    [ObservableProperty] private bool _syncSchema = true;
    [ObservableProperty] private bool _syncData = true;
    // Index maps 1:1 onto DataSyncMode (FullRefresh=0, Upsert=1, Mirror=2) — see SyncView.xaml combo items.
    [ObservableProperty] private int _dataModeIndex = 1;
    [ObservableProperty] private bool _dryRun = true;

    [ObservableProperty] private string _statusText = "Pick a source and target profile, then Load Schemas.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private string _elapsedText = "";
    private Stopwatch? _stopwatch;
    private DispatcherTimer? _elapsedTimer;

    public ObservableCollection<string> LogLines { get; } = new();

    public string RunButtonText => DryRun ? "Preview Plan" : "Run Sync";
    partial void OnDryRunChanged(bool value) => OnPropertyChanged(nameof(RunButtonText));

    public SyncViewModel()
    {
        ReloadProfiles();
    }

    public void ReloadProfiles()
    {
        var srcId = SourceProfile?.Id;
        var tgtId = TargetProfile?.Id;
        Profiles.Clear();
        foreach (var p in _profileStore.LoadAll().Where(p => p.Engine == DbEngine.PostgreSql).OrderBy(p => p.Name)) Profiles.Add(p);
        SourceProfile = srcId.HasValue ? Profiles.FirstOrDefault(p => p.Id == srcId) ?? Profiles.FirstOrDefault() : Profiles.FirstOrDefault();
        TargetProfile = tgtId.HasValue ? Profiles.FirstOrDefault(p => p.Id == tgtId) ?? Profiles.FirstOrDefault() : Profiles.FirstOrDefault();
    }

    partial void OnSourceProfileChanged(ConnectionProfile? value) => ReloadIfOther(value, _listedSourceId);
    partial void OnTargetProfileChanged(ConnectionProfile? value) => ReloadIfOther(value, _listedTargetId);

    private void ReloadIfOther(ConnectionProfile? picked, Guid? listedId)
    {
        if (listedId is null || picked is null || picked.Id == listedId) return;
        _ = LoadSchemasAsync();
    }

    [RelayCommand]
    private async Task LoadSchemasAsync()
    {
        if (SourceProfile is not { } source || TargetProfile is not { } target) { StatusText = "Pick both a source and target profile first."; return; }

        var load = ++_schemaLoad;
        _objectLoad++;
        var prevSrc = SourceSchema;
        var prevTgt = TargetSchema;

        // Never leave another connection's objects on screen while (or after failing at) loading this one.
        if (_listedSourceId != null && (_listedSourceId != source.Id || _listedTargetId != target.Id))
        {
            ShowSchemas(Array.Empty<DbObject>(), Array.Empty<DbObject>(), null, null);
            Tables.Clear("Loading…");
            Routines.Clear("Loading…");
        }
        _listedSourceId = source.Id;
        _listedTargetId = target.Id;

        try
        {
            IsBusy = true;
            StatusText = "Loading schemas...";

            var srcPwd = SecretProtector.Unprotect(source.EncryptedPasswordBase64);
            var tgtPwd = SecretProtector.Unprotect(target.EncryptedPasswordBase64);

            var srcTask = DbObjectInspector.InspectAsync(source.BuildConnectionString(srcPwd));
            var tgtTask = DbObjectInspector.InspectAsync(target.BuildConnectionString(tgtPwd));
            await Task.WhenAll(srcTask, tgtTask);
            if (load != _schemaLoad) return;

            ShowSchemas(srcTask.Result, tgtTask.Result, prevSrc, prevTgt);
            ShowObjects(srcTask.Result);
            StatusText = $"Loaded {SourceSchemas.Count} source / {TargetSchemas.Count} target schema(s).";
        }
        catch (Exception ex)
        {
            if (load != _schemaLoad) return;
            StatusText = $"ERROR loading schemas: {ex.Message}";
            if (SourceSchema is null) { Tables.Clear("Could not load."); Routines.Clear("Could not load."); }
        }
        finally
        {
            if (load == _schemaLoad) IsBusy = false;
        }
    }

    private void ShowSchemas(IEnumerable<DbObject> source, IEnumerable<DbObject> target, string? prevSrc, string? prevTgt)
    {
        static IEnumerable<string> Names(IEnumerable<DbObject> objs) =>
            objs.Where(o => o.Kind == DbObjectKind.Schema).Select(o => o.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

        _fillingSchemas = true;
        try
        {
            SourceSchemas.Clear();
            foreach (var s in Names(source)) SourceSchemas.Add(s);
            TargetSchemas.Clear();
            foreach (var s in Names(target)) TargetSchemas.Add(s);

            SourceSchema = SourceSchemas.Contains(prevSrc ?? "") ? prevSrc : SourceSchemas.FirstOrDefault();
            TargetSchema = TargetSchemas.Contains(prevTgt ?? "") ? prevTgt : (TargetSchemas.Contains(SourceSchema ?? "") ? SourceSchema : TargetSchemas.FirstOrDefault());
        }
        finally { _fillingSchemas = false; }
    }

    partial void OnSourceSchemaChanged(string? value) { if (!_fillingSchemas) _ = LoadObjectsAsync(); }

    private async Task LoadObjectsAsync()
    {
        var load = ++_objectLoad;
        if (SourceProfile is null || string.IsNullOrEmpty(SourceSchema)) { Tables.Clear("Pick a source schema."); Routines.Clear("Pick a source schema."); return; }
        Tables.Clear("Loading…");
        Routines.Clear("Loading…");
        try
        {
            var pwd = SecretProtector.Unprotect(SourceProfile.EncryptedPasswordBase64);
            var objs = await DbObjectInspector.InspectAsync(SourceProfile.BuildConnectionString(pwd));
            if (load == _objectLoad) ShowObjects(objs);
        }
        catch (Exception ex)
        {
            if (load != _objectLoad) return;
            StatusText = $"ERROR loading tables/functions: {ex.Message}";
            Tables.Clear("Could not load.");
            Routines.Clear("Could not load.");
        }
    }

    private void ShowObjects(IReadOnlyList<DbObject> objs)
    {
        var mine = objs.Where(o => string.Equals(o.Schema, SourceSchema, StringComparison.OrdinalIgnoreCase))
                       .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Tables.Fill(mine.Where(o => o.Kind == DbObjectKind.Table).Select(o => o.Name));
        Routines.Fill(mine.Where(o => o.Kind == DbObjectKind.Function).Select(o => o.DisplayName));
    }

    [RelayCommand]
    private async Task RunAsync()
    {
        if (SourceProfile is null || TargetProfile is null) { StatusText = "Pick both a source and target profile."; return; }
        if (string.IsNullOrWhiteSpace(SourceSchema) || string.IsNullOrWhiteSpace(TargetSchema)) { StatusText = "Pick a source and target schema."; return; }

        var tables = Tables.Ticked.ToList();
        var routines = Routines.Ticked.ToList();

        if (!SyncSchema && !SyncData) { StatusText = "Pick Schema, Data, or both."; return; }
        if (tables.Count == 0 && routines.Count == 0) { StatusText = "Select at least one table or function/procedure."; return; }
        if (SyncData && tables.Count == 0) { StatusText = "Data sync needs at least one table selected."; return; }

        var dataMode = (DataSyncMode)DataModeIndex;

        var srcPwd = SecretProtector.Unprotect(SourceProfile.EncryptedPasswordBase64);
        var tgtPwd = SecretProtector.Unprotect(TargetProfile.EncryptedPasswordBase64);

        var settings = _settingsStore.Load();
        var tools = PgToolsLocator.Locate(settings.PgBinDirOverride);

        // Schema-sync (new tables) and Full Refresh data both shell out to
        // pg_dump against the SOURCE server, so the same client/server
        // version guard used by Backup/Restore/Copy Schema applies here too.
        var needsPgTools = SyncSchema || dataMode == DataSyncMode.FullRefresh;
        if (needsPgTools && tools.MajorVersion.HasValue)
        {
            var serverMajor = await DatabaseAdmin.GetServerMajorVersionAsync(SourceProfile, srcPwd);
            if (serverMajor.HasValue && tools.MajorVersion.Value > serverMajor.Value)
            {
                var switched = ConfirmDialog.ShowVersionMismatch(
                    Application.Current?.MainWindow, "pg_dump", tools.Version ?? "?", serverMajor.Value, settings.PgBinDirOverride);
                StatusText = switched
                    ? "Switched PostgreSQL client tools — click again to retry."
                    : $"Blocked — pg_dump {tools.Version} is newer than the source server (PostgreSQL {serverMajor}.x).";
                return;
            }
        }

        if (!DryRun)
        {
            var what = new List<string>();
            if (SyncSchema) what.Add($"structure for {tables.Count} table(s) + {routines.Count} function/procedure(s)");
            if (SyncData) what.Add($"{dataMode} data for {tables.Count} table(s)");

            var danger = dataMode == DataSyncMode.Mirror || dataMode == DataSyncMode.FullRefresh;
            var extraWarning = dataMode == DataSyncMode.Mirror
                ? "\n\nMIRROR will DELETE target rows that don't exist in the source."
                : dataMode == DataSyncMode.FullRefresh && SyncData
                    ? "\n\nFULL REFRESH will TRUNCATE each selected table on the target before reloading it."
                    : "";

            var confirmed = ConfirmDialog.Confirm(
                Application.Current?.MainWindow,
                "Confirm sync",
                $"Sync {string.Join(" and ", what)}\n" +
                $"FROM '{SourceProfile.Database}'.{SourceSchema} @ {SourceProfile.Host}:{SourceProfile.Port}\n" +
                $"TO   '{TargetProfile.Database}'.{TargetSchema} @ {TargetProfile.Host}:{TargetProfile.Port}" +
                extraWarning + "\n\nProceed?",
                confirmText: "Yes, sync",
                danger: danger);
            if (!confirmed) { StatusText = "Cancelled."; return; }
        }

        LogLines.Clear();
        _cts = new CancellationTokenSource();
        IsBusy = true; CanCancel = true;
        StatusText = DryRun ? "Building preview..." : "Syncing...";
        ElapsedText = "00:00";
        _stopwatch = Stopwatch.StartNew();
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (_, _) => ElapsedText = FormatDuration(_stopwatch.Elapsed);
        _elapsedTimer.Start();

        try
        {
            var runner = new SchemaSyncRunner();
            runner.LogLine += (_, line) => AppendLog(line);

            var opts = new SyncOptions
            {
                SourceProfile = SourceProfile,
                SourcePassword = srcPwd,
                TargetProfile = TargetProfile,
                TargetPassword = tgtPwd,
                SourceSchema = SourceSchema!,
                TargetSchema = TargetSchema!,
                SyncSchema = SyncSchema,
                SyncData = SyncData,
                DataMode = dataMode,
                Tables = tables,
                RoutineSignatures = routines,
                DryRun = DryRun,
                PgDumpExe = tools.PgDump,
                PsqlExe = tools.Psql,
            };

            var result = await runner.RunAsync(opts, _cts.Token);

            _elapsedTimer.Stop();
            ElapsedText = FormatDuration(_stopwatch.Elapsed);

            if (result.Ok)
            {
                StatusText = $"{result.Summary} (took {ElapsedText})";
                if (!DryRun) NotificationService.NotifyCompletion("Sync complete", StatusText, success: true);
            }
            else
            {
                StatusText = $"Sync failed: {result.Summary}";
                NotificationService.NotifyCompletion("Sync failed", StatusText, success: false);
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog(">> Cancelled.");
            StatusText = "Cancelled.";
        }
        catch (Exception ex)
        {
            AppendLog($">> ERROR: {ex.Message}");
            StatusText = $"ERROR: {ex.Message}";
            NotificationService.NotifyCompletion("Sync error", StatusText, success: false);
        }
        finally
        {
            _elapsedTimer?.Stop();
            IsBusy = false; CanCancel = false;
            _cts?.Dispose(); _cts = null;
        }
    }

    [RelayCommand] private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void CopyLog()
    {
        if (LogLines.Count > 0)
            Clipboard.SetText(string.Join(Environment.NewLine, LogLines));
    }

    private void AppendLog(string line)
    {
        if (Application.Current?.Dispatcher.CheckAccess() == false)
            Application.Current.Dispatcher.BeginInvoke(() => AppendLog(line));
        else
            LogLines.Add(line);
    }

    private static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
}
