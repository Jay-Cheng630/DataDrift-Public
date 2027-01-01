using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using DataDrift.Core;
using DataDrift.Windows;
using Microsoft.Win32;

namespace DataDrift.App;

public partial class MainWindow : Window
{
    private StateStore? store;
    private FileStream? stateLock;
    private readonly ObservableCollection<MigrationRecord> records = [];
    private readonly Scanner scanner = new(new WindowsProbe());
    private CancellationTokenSource? cancellation;
    private HistoryEntry? displayed;
    private Guid? freshScan;
    private HistoryEntry[] selectedHistory = [];
    private int historyLoadVersion;
    private HistoryCursor? nextHistory;
    private bool historyLoading;
    private int historyPageNumber = 1;
    private MigrationRecord? Selected => RecordList.SelectedItem as MigrationRecord;

    public MainWindow()
    {
        InitializeComponent();
        Pages.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != Pages || Pages.SelectedItem is not TabItem tab || !Pages.IsLoaded) return;
            Fade(tab, .65);
            if (tab == GrowthPage) LoadGrowth();
        };
        foreach (var button in new[] { StartButton, ScanButton, AddButton, BatchButton, Theme })
        {
            button.MouseEnter += (_, _) => Fade(button, .82);
            button.PreviewMouseLeftButtonDown += (_, _) => Fade(button, .72);
        }

        static void Fade(UIElement element, double from)
        {
            if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast) return;
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(150))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        }
        Kinds.ItemsSource = new[] { "全部类型" }.Concat(Enum.GetValues<DifferenceKind>().Select(UserText.Difference));
        Kinds.SelectedIndex = 0;
        Title = $"DataDrift · V{ProductInfo.Version}";
        VersionLabel.Text = "DataDrift";
        RecordList.ItemContainerGenerator.StatusChanged += (_, _) => UpdateLabels();
        DifferenceGrid.SelectionChanged += (_, _) => UpdateControls();
        RedactPrefix.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            string stateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DataDrift");
            // Explicit acceptance-test isolation; ordinary launches always use the per-user location.
            var args = Environment.GetCommandLineArgs();
            if (args.Length == 3 && args[1] == "--test-state")
                stateRoot = PathPolicy.LocalDirectory(args[2]);
            store = new StateStore(stateRoot);
            scanner = new Scanner(new WindowsProbe(), store.Root);
            stateLock = store.AcquireSession();
            foreach (var r in store.LoadRecords())
                records.Add(r);
            RecordList.ItemsSource = records;
            StateLocation.Text = "状态目录：" + store.Root;
            Loaded += async (_, _) =>
            {
                if (records.Count > 0) RecordList.SelectedIndex = 0;
                else await LoadSelectedAsync();
                await RefreshOverviewAsync();
            };
            UpdateControls();
        }
        catch (Exception ex)
        {
            stateLock?.Dispose();
            stateLock = null;
            store = null;
            Actions.IsEnabled = false;
            HistoryActions.IsEnabled = false;
            ExportActions.IsEnabled = false;
            UpdateControls();
            ShowError("状态读取失败；原文件保留，不自动覆盖。", ex);
        }
        Closing += (_, e) => { if (cancellation is not null) { cancellation.Cancel(); e.Cancel = true; Status.Text = "正在取消并保存扫描状态，请完成后再关闭。"; } };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += Monitor_Tick;
        timer.Start();
        Closed += (_, _) =>
        {
            timer.Stop();
            foreach (var monitor in monitors.Values) monitor.Dispose();
            stateLock?.Dispose();
        };
    }
    private void ShowError(string label, Exception ex)
    {
        Status.Text = label + " " + ex.Message;
        MessageBox.Show(this, Status.Text, "DataDrift", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private void Theme_Click(object sender, RoutedEventArgs e) =>
        ThemeName.Text = ((App)Application.Current).SwitchTheme();

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var dialog = Dialog("关于 DataDrift", 380, out var panel);
        panel.Children.Add(new Image { Source = Brand.Source, Width = 56, Height = 56 });
        panel.Children.Add(new TextBlock { Text = Title, Style = (Style)FindResource("Heading"),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 6) });
        panel.Children.Add(new TextBlock { Text = "应用数据回流与分叉检测软件", Style = (Style)FindResource("Caption"),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 24) });
        panel.Children.Add(new Button { Content = "关闭", IsDefault = true, IsCancel = true, MinWidth = 84,
            HorizontalAlignment = HorizontalAlignment.Center });
        dialog.ShowDialog();
    }

    private readonly Dictionary<Guid, string> labels = [];
    private Guid? scanning;
    private int overviewVersion;

    private void UpdateLabels()
    {
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (RecordList.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem row)
                row.Tag = record.Paused ? "已暂停" : scanning == record.Id ? "扫描中…" :
                    (monitorErrors.Contains(record.Id) ? "自动复核失败" : labels.GetValueOrDefault(record.Id, "尚未扫描")) + (record.AutoMonitor ?
                        monitors.GetValueOrDefault(record.Id)?.Degraded == true ? " · 定时复核" : " · 监测中" : "");
        }
    }

    private async Task RefreshOverviewAsync()
    {
        if (store is null)
            return;
        int version = ++overviewVersion;
        foreach (var id in monitors.Keys.Where(id => !records.Any(r => r.Id == id && r.AutoMonitor && !r.Paused)).ToArray())
        {
            monitors[id].Dispose();
            monitors.Remove(id);
            monitorErrors.Remove(id);
        }
        foreach (var r in records.Where(r => r.AutoMonitor && !r.Paused))
            if (!monitors.ContainsKey(r.Id)) monitors[r.Id] = new();
        if (records.Count == 0) { Overview.Text = "尚未登记迁移关系"; return; }
        var registered = records.ToArray();
        (Guid Id, DateTimeOffset Finished, bool Reliable, Assessment Assessment)[] latest;
        try
        {
            latest = await Task.Run(() => registered.Select(r => store.LoadHistory(r.Id, 1).FirstOrDefault()).OfType<HistoryEntry>()
                .Select(h => (Id: h.Record.Id, h.Snapshot.Finished, Reliable: Analysis.Reliable(h.Snapshot), h.Assessment)).ToArray());
        }
        catch (Exception ex) { Status.Text = "概览读取失败：" + ex.Message; return; }
        if (version != overviewVersion) return;
        labels.Clear();
        foreach (var h in latest)
            labels[h.Id] = !h.Reliable ? "扫描不完整" :
                h.Assessment.Findings.All(f => f.Kind == FindingKind.Normal) ? "正常" :
                h.Assessment.Findings.Any(f => f.Kind is not (FindingKind.Normal or FindingKind.NoBaseline or FindingKind.Unknown)) ? "需要关注" : "待确认";
        UpdateLabels();
        int normal = latest.Count(h => !monitorErrors.Contains(h.Id) && h.Reliable && h.Assessment.Findings.All(f => f.Kind == FindingKind.Normal));
        int attention = latest.Count(h => h.Assessment.Findings.Any(f => f.Kind is not (FindingKind.Normal or FindingKind.NoBaseline or FindingKind.Unknown)));
        string recent = latest.Length == 0 ? "尚无" : latest.Max(x => x.Finished).ToLocalTime().ToString("G");
        Overview.Text = $"登记 {records.Count}    正常 {normal}    关注 {attention}"
            + $"    暂停 {records.Count(r => r.Paused)}\n最近扫描  {recent}";
    }
    private Window Dialog(string title, double width, out StackPanel panel)
    {
        panel = new StackPanel { Margin = new Thickness(28) };
        var surround = new GlassBorder { Child = panel };
        surround.SetResourceReference(Border.BackgroundProperty, "Dialog");
        return new Window
        {
            Owner = this, Icon = Icon, Title = title, Width = width, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("Shell"),
            Content = surround
        };
    }

    private bool Confirm(string title, string message, string action, bool destructive = false)
    {
        var dialog = Dialog(title, 474, out var panel);
        panel.Children.Add(new TextBlock { Text = destructive ? "停止监测这条迁移关系？" : "将本次扫描设为基线？", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 12, 0, 22), TextWrapping = TextWrapping.Wrap });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsDefault = true, IsCancel = true, MinWidth = 84 };
        var accept = new Button { Content = action, Margin = new Thickness(10, 0, 0, 0), MinWidth = 96 };
        if (destructive) accept.SetResourceReference(ForegroundProperty, "Danger");
        else accept.Style = (Style)FindResource("Primary");
        accept.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        panel.Children.Add(actions);
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }

    private MigrationRecord? EditRecord(MigrationRecord? existing)
    {
        var dialog = Dialog(existing is null ? "添加迁移关系" : "编辑迁移关系", 680, out var panel);
        panel.Children.Add(new TextBlock { Text = "选择要比较的目录", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 18) });
        panel.Children.Add(new TextBlock { Text = "名称" });
        var name = new TextBox { TabIndex = 0, Margin = new Thickness(0, 4, 0, 14), Text = existing?.Name ?? "" };
        System.Windows.Automation.AutomationProperties.SetName(name, "名称");
        panel.Children.Add(name);
        int tab = 1;
        TextBox AddPath(string label, string text)
        {
            panel.Children.Add(new TextBlock { Text = label });
            var row = new DockPanel();
            var browse = new Button { Content = "选择目录…", Margin = new Thickness(8, 4, 0, 10) };
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            var box = new TextBox { Text = text, TabIndex = tab++, Margin = new Thickness(0, 4, 0, 10) };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            System.Windows.Automation.AutomationProperties.SetName(browse, "选择" + label);
            browse.TabIndex = tab++;
            row.Children.Add(box);
            panel.Children.Add(row);
            browse.Click += (_, _) => { var picker = new OpenFolderDialog(); if (picker.ShowDialog(dialog) == true) box.Text = picker.FolderName; };
            return box;
        }
        var original = AddPath("原始目录（不存在的原路径可手动输入）", existing?.OriginalPath ?? "");
        var target = AddPath("预期迁移目标", existing?.TargetPath ?? "");
        panel.Children.Add(new TextBlock { Text = "只登记和读取，不创建或修改目录联接。改变路径将创建新记录身份。", TextWrapping = TextWrapping.Wrap });
        MigrationRecord? result = null;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var save = new Button { Style = (Style)FindResource("Primary"), Content = "保存记录", IsDefault = true, MinWidth = 92, Margin = new Thickness(0, 0, 8, 0) };
        actions.Children.Add(save);
        actions.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 80, Margin = new Thickness(0) });
        panel.Children.Add(actions);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        error.SetResourceReference(ForegroundProperty, "Danger");
        dialog.Loaded += (_, _) => name.Focus();
        save.Click += (_, _) =>
        {
            var field = original;
            try
            {
                string a = PathPolicy.LocalDirectory(original.Text);
                field = target;
                string b = PathPolicy.LocalDirectory(target.Text);
                var probe = new WindowsProbe();
                field = original;
                probe.ValidateStateBoundary(a, store!);
                field = target;
                probe.ValidateStateBoundary(b, store!);
                field = name;
                if (string.IsNullOrWhiteSpace(name.Text))
                    throw new ArgumentException("请输入名称。");
                bool unchanged = existing is not null && a.Equals(existing.OriginalPath, StringComparison.OrdinalIgnoreCase) && b.Equals(existing.TargetPath, StringComparison.OrdinalIgnoreCase);
                result = new(unchanged ? existing!.Id : Guid.NewGuid(), name.Text.Trim(), a, b, existing?.Method ?? MigrationMethod.Junction, existing?.Paused ?? false,
                    existing?.BackupPaths, unchanged && existing!.AutoMonitor);
                dialog.DialogResult = true;
            }
            catch (Exception ex)
            {
                error.Text = ex.Message;
                panel.Children.Remove(error);
                panel.Children.Insert(panel.Children.IndexOf(field == name ? name : (UIElement)field.Parent) + 1, error);
                field.Focus();
            }
        };
        return dialog.ShowDialog() == true ? result : null;
    }
    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (store is null)
            return;
        var r = EditRecord(null);
        if (r is null)
            return;
        try
        {
            store.SaveRecords(records.Append(r));
            records.Add(r);
            RecordList.SelectedItem = r;
            await RefreshOverviewAsync();
        }
        catch (Exception ex) { ShowError("保存失败。", ex); }
    }
    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } old)
            return;
        var edited = EditRecord(old);
        if (edited is null)
            return;
        try
        {
            store!.SaveRecords(records.Select(r => r.Id == old.Id ? edited : r));
            records[records.IndexOf(old)] = edited;
            RecordList.SelectedItem = edited;
            await RefreshOverviewAsync();
        }
        catch (Exception ex) { ShowError("保存失败。", ex); }
    }
    private async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } old)
            return;
        var edited = sender == MonitorButton ? old with { AutoMonitor = !old.AutoMonitor } : old with { Paused = !old.Paused };
        try
        {
            store!.SaveRecords(records.Select(r => r.Id == old.Id ? edited : r));
            records[records.IndexOf(old)] = edited;
            RecordList.SelectedItem = edited;
            await RefreshOverviewAsync();
        }
        catch (Exception ex) { ShowError("保存失败。", ex); }
    }
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } r)
            return;
        if (!Confirm("删除登记", $"删除“{r.Name}”的监测登记？目录和文件不会被删除，已有历史保留在状态目录。", "删除登记", true))
            return;
        try
        {
            store!.SaveRecords(records.Where(x => x.Id != r.Id));
            records.Remove(r);
            await RefreshOverviewAsync();
        }
        catch (Exception ex) { ShowError("保存失败。", ex); }
    }
    private async void Record_Changed(object sender, SelectionChangedEventArgs e)
    {
        freshScan = null;
        pinned = null;
        PinLabel.Text = "";
        historyPageNumber = 1;
        await LoadSelectedAsync();
    }
    private async void LatestHistory_Click(object sender, RoutedEventArgs e)
    {
        historyPageNumber = 1;
        await LoadSelectedAsync();
    }
    private async void EarlierHistory_Click(object sender, RoutedEventArgs e)
    {
        if (nextHistory is null || historyLoading || cancellation is not null)
            return;
        historyPageNumber++;
        await LoadSelectedAsync(nextHistory);
    }
    private async Task LoadSelectedAsync(HistoryCursor? before = null)
    {
        int request = ++historyLoadVersion;
        ClearObservation();
        HistoryPageLabel.Text = "";
        historyLoading = false;
        nextHistory = null;
        selectedHistory = [];
        TechnicalDetails.Clear();
        HistoryList.ItemsSource = null;
        if (Selected is not { } record)
        {
            Conclusion.Text = records.Count == 0 ? "添加第一条迁移关系" : "请选择左侧的迁移关系";
            Relation.Text = records.Count == 0
                ? "点击左上角“添加迁移关系”，填写迁移前的原路径和现在的目标路径。\n原目录已不存在时，直接填写旧路径，无需重新创建。"
                : "选择后可查看最近的扫描结果，或点击“扫描”检查当前目录。";
            UpdateControls();
            return;
        }
        Relation.Text = $"{record.Name}{(record.Paused ? " [已暂停]" : "")}\n"
            + $"原位置：{Path.GetFileName(record.OriginalPath)} → 预期目标：{Path.GetFileName(record.TargetPath)}";
        TechnicalDetails.Text = $"原路径：{record.OriginalPath}\n目标：{record.TargetPath}";
        Conclusion.Text = "正在读取扫描历史…";
        Details.Visibility = Visibility.Visible;
        historyLoading = true;
        UpdateControls();
        try
        {
            var page = await Task.Run(() => store!.LoadHistoryPage(record.Id, before));
            if (request != historyLoadVersion || Selected?.Id != record.Id)
                return;
            var history = page.Entries;
            nextHistory = page.Next;
            HistoryPageLabel.Text = $"第 {historyPageNumber} 页，本页 {history.Length} 次观察";
            selectedHistory = history;
            HistoryList.SelectionChanged -= History_Changed;
            HistoryList.ItemsSource = history;
            if (history.Length > 0)
                HistoryList.SelectedIndex = 0;
            HistoryList.SelectionChanged += History_Changed;
            if (history.Length > 0)
                await DisplayAsync(history[0]);
            else
                Conclusion.Text = record.Paused ? "已暂停，恢复后可扫描" : "尚无记录，点击“扫描”检查这两个目录";
        }
        catch (Exception ex)
        {
            if (request != historyLoadVersion) return;
            Conclusion.Text = "历史读取失败";
            ShowError("历史读取失败，原文件保留。", ex);
        }
        finally { if (request == historyLoadVersion) { historyLoading = false; UpdateControls(); } }
    }
    private async void History_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (cancellation is not null || HistoryList.SelectedItem is not HistoryEntry item)
            return;
        try
        {
            await DisplayAsync(item);
        }
        catch (Exception ex) { Conclusion.Text = "历史显示失败"; ShowError("历史显示失败。", ex); }
    }
    private FileDifference[] rows = [], filtered = [];
    private int generation;
    private async void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) await FilterAsync();
    }
    private async Task FilterAsync()
    {
        var source = rows;
        int request = ++generation;
        FilterExport.IsEnabled = false;
        DifferenceGrid.ItemsSource = null;
        if (Search.IsKeyboardFocused)
        {
            Matches.Text = "正在筛选…";
            await Task.Delay(180);
        }
        if (request != generation) return;
        string term = Search.Text;
        int sort = SortBy.SelectedIndex;
        DifferenceKind? kind = Kinds.SelectedIndex > 0 ? Enum.GetValues<DifferenceKind>()[Kinds.SelectedIndex - 1] : null;
        var result = await Task.Run(() =>
        {
            if (sort == 0 && kind == null && term.Length == 0)
                return source;
            var hits = source.Where(x => (kind == null || x.Kind == kind)
                && x.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            IEnumerable<FileDifference> sorted = sort switch
            {
                1 => hits.OrderByDescending(x => Math.Max(x.Original?.Length ?? 0, x.Target?.Length ?? 0)),
                3 => hits.OrderBy(x => x.Kind),
                4 => hits.OrderByDescending(x => Math.Abs((x.Original?.Length ?? 0) - (x.Target?.Length ?? 0))),
                2 => hits.OrderByDescending(x => Math.Max(x.Original?.LastWriteUtc.Ticks ?? 0, x.Target?.LastWriteUtc.Ticks ?? 0)),
                _ => hits
            };
            return sort == 0 ? hits : sorted.ToArray();
        });
        if (request != generation) return;
        FilterExport.IsEnabled = displayed != null;
        filtered = result;
        DifferenceGrid.ItemsSource = result.Take(2000).ToArray();
        Matches.Text = displayed is not { Snapshot: var scan } ? "请先选择扫描记录。" :
            Analysis.Reliable(scan) && Analysis.SameObject(scan.Original.Endpoint, scan.Target.Endpoint) ? "两端指向同一目录，无需比较。" :
            (Analysis.Reliable(scan) ? "独立目录" : "扫描不完整，无法核验") +
            $" · 共 {source.Length} 项，匹配 {result.Length} 项，显示 {Math.Min(result.Length, 2000)} 项"
            + (result.Length == 0 && source.Length > 0 ? " · 没有符合条件的文件" : "");
    }

    private static string Changes(ScanSnapshot current, ScanSnapshot? previous, string label, List<string[]> rows)
    {
        if (previous == null || previous.RecordId != current.RecordId || previous.Finished > current.Started ||
            !Analysis.Reliable(previous) || !Analysis.Reliable(current))
        {
            rows.Add([label, "—", "—", "—", "不可比"]);
            return label + "：没有可比较的完整记录";
        }
        string Side(string side, DirectorySnapshot a, DirectorySnapshot b)
        {
            string title = label + " · " + side;
            if (Analysis.Changes(a, b) is not { } d)
            {
                rows.Add([title, "—", "—", "—", "不可比"]);
                return "目录身份或文件记录不可比";
            }
            rows.Add([title, $"{d.Added:N0}", $"{d.Removed:N0}", $"{d.Changed:N0}", $"{d.Bytes:+#,0;-#,0;0}"]);
            return $"文件 {d.Added-d.Removed:+#;-#;0}，逻辑字节 {d.Bytes:+#;-#;0}，新增 {d.Added}，减少 {d.Removed}，身份或元数据变化 {d.Changed}";
        }
        return $"{label}（{previous.Finished.ToLocalTime():G}）\n原目录：{Side("原", previous.Original,current.Original)}\n目标：{Side("目标", previous.Target,current.Target)}";
    }

    private int observationVersion;
    private void ClearObservation()
    {
        observationVersion++;
        displayed = null;
        rows = filtered = [];
        FilterExport.IsEnabled = false;
        generation++;
        ResetGrowth();
        DifferenceGrid.ItemsSource = null;
        Comparison.Visibility = Visibility.Collapsed;
        EvidenceScroll.ScrollToHome();
        Relation.Text = "";
        Signal.Visibility = Findings.Visibility = Visibility.Collapsed;
        Conclusion.ClearValue(ForegroundProperty);
        EvidenceText.Clear();
        Details.Visibility = EvidenceText.Visibility = Visibility.Collapsed;
        Matches.Text = ReportSelection.Text = "请先扫描或选择一条历史记录。";
    }
    private async Task DisplayAsync(HistoryEntry item)
    {
        ClearObservation();
        int request = observationVersion;
        Conclusion.Text = "正在比较扫描记录…";
        Relation.Text = item.Record.Name;
        TechnicalDetails.Clear();
        UpdateControls();
        var s = item.Snapshot;
        var prior = selectedHistory.FirstOrDefault(h => h.Snapshot.Finished <= s.Started && h.Snapshot.Id != s.Id && Analysis.Reliable(h.Snapshot));
        List<string[]> deltas = [["参照 · 目录", "新增", "减少", "身份或元数据变化", "逻辑变化 (B)"]];
        var (differences, summary) = await Task.Run(() =>
        {
            var baseline = store!.LoadBaseline(s.RecordId);
            var reference = baseline?.ConfirmedAt <= s.Started ? baseline.Snapshot : null;
            return (Analysis.Compare(s, item.ContentChecks), Changes(s, reference, "当前有效基线", deltas) + "\n" +
                Changes(s, prior?.Snapshot, "本页上次有效扫描", deltas));
        });
        if (request != observationVersion)
            return;
        displayed = item;
        var findings = item.Assessment.Findings;
        string verdict = s.Original.Coverage.State == ScanState.Cancelled || s.Target.Coverage.State == ScanState.Cancelled ? "扫描已取消" :
            !Analysis.Reliable(s) ? "扫描不完整" :
            Analysis.SameObject(s.Original.Endpoint, s.Target.Endpoint) ? "两端指向同一目录" : "两端为独立目录";
        Conclusion.Text = verdict;
        Findings.Text = string.Join("   ·   ", findings.Where(f => f.Kind is not (FindingKind.Normal or FindingKind.Incomplete))
            .Select(f => UserText.Finding(f.Kind)));
        Findings.Visibility = Findings.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReportSelection.Text = $"{Selected?.Name ?? item.Record.Name}  ·  扫描开始于 {s.Started.ToLocalTime():G}";
        Details.Visibility = EvidenceText.Visibility = Visibility.Visible;
        Conclusion.SetResourceReference(ForegroundProperty, !Analysis.Reliable(s) ? "Danger" :
            Analysis.SameObject(s.Original.Endpoint, s.Target.Endpoint) ? "Accent" : "Warn");
        Signal.Text = !Analysis.Reliable(s) ? "\uE7BA" :
            Analysis.SameObject(s.Original.Endpoint, s.Target.Endpoint) ? "\uE71B" : "\uE8AB";
        Signal.Visibility = Comparison.Visibility = Visibility.Visible;
        Table(Sides, [["目录", "完整性", "文件数", "逻辑大小", "端点内去重"], SideRow("原目录", s.Original), SideRow("目标目录", s.Target)]);
        Table(Deltas, deltas);
        Relation.Text = $"{(freshScan == s.Id ? "本次扫描" : "历史记录")}  ·  {s.Finished.ToLocalTime():G}\n"
            + $"原位置   {Path.GetFileName(s.Original.Endpoint.Path)}  ·  {UserText.Kind(s.Original.Endpoint.Kind)}       "
            + $"预期目标   {Path.GetFileName(s.Target.Endpoint.Path)}  ·  {UserText.Kind(s.Target.Endpoint.Kind)}";
        TechnicalDetails.Text = $"原路径：{s.Original.Endpoint.Path}\n"
            + $"记录的链接目标：{s.Original.Endpoint.LinkTarget ?? "无 / 未知"}\n"
            + $"预期目标：{s.Target.Endpoint.Path}\n原身份：{s.Original.Endpoint.Identity}\n"
            + $"目标身份：{s.Target.Endpoint.Identity}";
        foreach (var finding in findings)
            TechnicalDetails.AppendText($"\n\n{UserText.Finding(finding.Kind)}\n基线：{finding.Evidence.Baseline}\n当前：{finding.Evidence.Current}");
        EvidenceText.Text = EvidenceSummary(item);
        EvidenceText.ScrollToHome();
        rows = differences;
        if (Pages.SelectedItem == GrowthPage) LoadGrowth();
        EvidenceText.AppendText("\n" + summary + "\n首次观察 / 本次观察（未再次报告不代表已修复）：\n" +
            string.Join("\n", item.Assessment.Findings.Select(f => $"{UserText.Finding(f.Kind)}：{(f.FirstObservedAt ?? f.ObservedAt).ToLocalTime():G} / {f.ObservedAt.ToLocalTime():G}")));
        await FilterAsync();
        UpdateControls();
    }
    private static string[] SideRow(string title, DirectorySnapshot side)
    {
        static string Size(long bytes) => bytes switch
        {
            >= 1073741824 => $"{bytes / 1073741824d:N2} GiB",
            >= 1048576 => $"{bytes / 1048576d:N2} MiB",
            >= 1024 => $"{bytes / 1024d:N2} KiB",
            _ => $"{bytes} B"
        };
        var c = side.Coverage;
        return [title, UserText.State(c.State), $"{c.Files:N0}", Size(c.LogicalBytes), Size(c.UniqueLogicalBytes)];
    }

    private static void Table(Grid grid, List<string[]> rows)
    {
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();
        foreach (var weight in new[] { 2.4, 1, 1, 1.8, 1.6 })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
        for (int i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int j = 0; j < rows[i].Length; j++)
            {
                var cell = new TextBlock
                {
                    Text = rows[i][j], Padding = new Thickness(10, 8, 10, 6),
                    TextAlignment = j == 0 ? TextAlignment.Left : TextAlignment.Right,
                    FontSize = i == 0 ? 13 : 14, TextWrapping = TextWrapping.Wrap
                };
                cell.SetResourceReference(TextBlock.ForegroundProperty, i == 0 ? "Muted" : "Ink");
                cell.MinHeight = 36;
                if (i == 0)
                {
                    cell.FontWeight = FontWeights.SemiBold;
                    cell.SetResourceReference(TextBlock.BackgroundProperty, "Header");
                }
                var line = new Border { Child = cell, BorderThickness = new Thickness(0, 0, 0, 1) };
                line.SetResourceReference(BorderBrushProperty, "Rule");
                Grid.SetRow(line, i);
                Grid.SetColumn(line, j);
                grid.Children.Add(line);
            }
        }
    }

    private static string EvidenceSummary(HistoryEntry item)
    {
        var scan = item.Snapshot;
        var text = new System.Text.StringBuilder();
        text.AppendLine($"观察完成：{scan.Finished.ToLocalTime():G}");
        foreach (var side in new[] { ("原目录", scan.Original), ("目标", scan.Target) })
        {
            var coverage = side.Item2.Coverage;
            text.AppendLine($"{side.Item1}：{UserText.State(coverage.State)}，文件 {coverage.Files:N0}");
            text.AppendLine($"逻辑字节 {coverage.LogicalBytes:N0}，端点内去重 {coverage.UniqueLogicalBytes:N0}");
        }
        foreach (var finding in item.Assessment.Findings)
        {
            text.AppendLine();
            text.AppendLine($"【{UserText.Finding(finding.Kind)}】");
            text.AppendLine($"依据：{finding.Evidence.Basis}");
            if (finding.Limitations.Length > 0)
                text.AppendLine("限制：" + string.Join("；", finding.Limitations));
            text.AppendLine($"人工核实：{finding.ManualCheck}");
        }
        foreach (var check in item.ContentChecks ?? [])
            text.AppendLine($"内容校验 {check.RelativePath}：{UserText.Difference(check.Result)}，{check.ObservedAt.ToLocalTime():G}");
        return text.ToString();
    }
    private void Busy(bool value)
    {
        UpdateControls();
        CancelButton.IsEnabled = value;
        Progress.IsIndeterminate = value;
    }
    private void UpdateControls()
    {
        bool busy = cancellation is not null || historyLoading || store is null;
        Welcome.Visibility = records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Workspace.Visibility = Library.Visibility = Actions.Visibility = records.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        StartButton.IsEnabled = AddButton.IsEnabled = !busy;
        CancelButton.Visibility = Progress.Visibility = cancellation is null ? Visibility.Collapsed : Visibility.Visible;
        ScanButton.Visibility = cancellation is null ? Visibility.Visible : Visibility.Collapsed;
        MonitorButton.IsEnabled = !busy && Selected != null;
        MonitorButton.Content = Selected?.AutoMonitor == true ? "关闭监测" : "开启监测";
        PauseButton.Content = Selected?.Paused == true ? "恢复" : "暂停";
        RecordList.IsEnabled = !busy;
        HistoryList.IsEnabled = !busy;
        HistoryActions.IsEnabled = !busy;
        Pin.IsEnabled = displayed != null;
        ComparePinned.IsEnabled = pinned != null && displayed != null && pinned.Snapshot.Id != displayed.Snapshot.Id;
        EarlierHistoryButton.IsEnabled = !busy && nextHistory is not null;
        EditButton.IsEnabled = PauseButton.IsEnabled = DeleteButton.IsEnabled = !busy && Selected is not null;
        BatchButton.IsEnabled = !busy && records.Any(r => !r.Paused);
        ScanButton.IsEnabled = !busy && Selected is { Paused: false };
        BaselineButton.IsEnabled = !busy && displayed is { } item && item.Snapshot.Id == freshScan
            && Analysis.Reliable(item.Snapshot);
        var file = DifferenceGrid.SelectedItem as FileDifference;
        bool large = file?.Original?.Length > ContentVerifier.MaxFileBytes || file?.Target?.Length > ContentVerifier.MaxFileBytes;
        HashButton.IsEnabled = !busy && !large && displayed != null && Analysis.Reliable(displayed.Snapshot)
            && file is { Original: not null, Target: not null };
        HashHint.Text = busy ? "任务处理中" : displayed == null ? "请先选择扫描记录" :
            !Analysis.Reliable(displayed.Snapshot) ? "扫描不完整，无法校验" :
            large ? "单侧文件超过 64 GiB" : HashButton.IsEnabled ? "" : "请选择两侧都存在的文件";
        ExportActions.IsEnabled = !busy && displayed is not null;
        CancelButton.IsEnabled = cancellation is not null;
    }
    private readonly Dictionary<Guid, ChangeMonitor> monitors = [];
    private readonly HashSet<Guid> monitorErrors = [];

    private int monitorCursor;
    private async void Monitor_Tick(object? sender, EventArgs e)
    {
        if (store == null || cancellation != null || historyLoading || !IsEnabled || !IsLoaded ||
            System.Windows.Interop.ComponentDispatcher.IsThreadModal) return;
        if (monitors.Count == 0) return;
        MigrationRecord? record = null;
        for (int i = 0; i < records.Count; i++)
        {
            monitorCursor %= records.Count;
            var next = records[monitorCursor++];
            if (!next.AutoMonitor || next.Paused || !monitors.TryGetValue(next.Id, out var watch) ||
                !watch.Take(DateTimeOffset.UtcNow)) continue;
            record = next;
            break;
        }
        if (record == null) return;
        var monitor = monitors[record.Id];
        cancellation = new CancellationTokenSource();
        Busy(true);
        try
        {
            Status.Text = $"正在复核 {record.Name}";
            await Task.Run(() => monitor.Watch(record, store));
            var scan = await ScanOneAsync(record, store, cancellation.Token, true);
            monitorErrors.Remove(record.Id);
            bool current = Selected?.Id == record.Id;
            bool browsing = current && (historyPageNumber != 1 || HistoryList.SelectedIndex > 0 ||
                Pages.SelectedItem != ScanPage);
            if (current)
            {
                freshScan = null;
                if (!browsing) await LoadSelectedAsync();
            }
            await RefreshOverviewAsync();
            string outcome = cancellation.IsCancellationRequested ? "已取消" :
                Analysis.Reliable(scan) ? "复核完成" : "复核不完整，请查看证据";
            Status.Text = $"{record.Name} · {outcome}  {DateTime.Now:T}" +
                (browsing ? " · 保留当前视图，可在扫描历史查看最新记录" : "") +
                (monitor.Degraded ? " · 事件监听受限，定时复核" : "");
        }
        catch (Exception ex)
        {
            monitorErrors.Add(record.Id);
            UpdateLabels();
            Status.Text = $"{record.Name} · 自动复核失败：{ex.Message}";
            if (Selected?.Id == record.Id)
            {
                freshScan = null;
                if (Pages.SelectedItem == ScanPage && historyPageNumber == 1 && HistoryList.SelectedIndex <= 0)
                {
                    ClearObservation();
                    Conclusion.Text = "自动复核失败";
                    Conclusion.SetResourceReference(ForegroundProperty, "Danger");
                    Relation.Text = ex.Message + "。请检查目录和磁盘，或从扫描历史查看旧记录。";
                }
            }
        }
        finally { cancellation.Dispose(); cancellation = null; Busy(false); }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || store == null) return;
        bool batch = sender == BatchButton;
        MigrationRecord[] queue = batch ? records.ToArray() : Selected is { } one ? [one] : [];
        cancellation = new CancellationTokenSource();
        Busy(true);
        freshScan = null;
        int done = 0, failed = 0, skipped = 0, cancelled = 0;
        if (batch)
        {
            BatchResult.Items.Clear();
            BatchHint.Visibility = Visibility.Collapsed;
            BatchResult.Visibility = Visibility.Visible;
        }
        try
        {
            foreach (var record in queue)
            {
                string outcome;
                if (record.Paused) { skipped++; outcome = "暂停，跳过"; }
                else if (cancellation.IsCancellationRequested) { cancelled++; outcome = "已取消，未开始"; }
                else
                {
                    try
                    {
                        var snapshot = await ScanOneAsync(record, store, cancellation.Token);
                        monitorErrors.Remove(record.Id);
                        if (snapshot.Original.Coverage.State == ScanState.Cancelled || snapshot.Target.Coverage.State == ScanState.Cancelled)
                        { cancelled++; outcome = "已取消，保留已观察范围"; }
                        else if (!Analysis.Reliable(snapshot))
                        { failed++; outcome = "扫描未完成，请查看证据"; }
                        else
                        {
                            done++;
                            outcome = "扫描完成";
                            if (!batch && !cancellation.IsCancellationRequested) freshScan = snapshot.Id;
                        }
                    }
                    catch (Exception ex) { failed++; outcome = "失败：" + ex.Message; }
                }
                if (batch) BatchResult.Items.Add(new { record.Name, Outcome = outcome });
                else Status.Text = outcome;
            }
            historyPageNumber = 1;
            await LoadSelectedAsync();
            await RefreshOverviewAsync();
            if (batch)
                Status.Text = $"完成 {done}，失败或不完整 {failed}，跳过 {skipped}，取消 {cancelled}。详见“批量结果”。";
        }
        finally { cancellation.Dispose(); cancellation = null; Busy(false); }
    }
    private async Task<ScanSnapshot> ScanOneAsync(MigrationRecord record, StateStore state, CancellationToken token, bool automatic = false)
    {
        scanning = record.Id;
        UpdateLabels();
        Status.Text = $"正在扫描 {record.Name}";
        bool reporting = true;
        var progress = new Progress<ScanProgress>(p =>
        {
            if (reporting && !token.IsCancellationRequested)
                Status.Text = $"{record.Name} · {p.Phase} · {p.Files:N0} 文件";
        });
        try
        {
            return await Task.Run(async () =>
            {
                var probe = new WindowsProbe();
                probe.ValidateStateBoundary(record.OriginalPath, state);
                probe.ValidateStateBoundary(record.TargetPath, state);
                var baseline = state.LoadBaseline(record.Id);
                var history = state.LoadHistory(record.Id);
                var scan = await scanner.ScanAsync(record, progress, token);
                var previous = history.FirstOrDefault(h => Analysis.Reliable(h.Snapshot) && h.Snapshot.Finished <= scan.Started);
                var assessment = Analysis.Assess(scan, baseline, previous?.Snapshot);
                // A quiet periodic check should not fill the disk with identical snapshots.
                var latest = history.FirstOrDefault();
                if (!automatic || latest == null || !Analysis.Unchanged(latest.Snapshot, scan) ||
                    !latest.Assessment.Findings.Select(f => f.Kind).SequenceEqual(assessment.Findings.Select(f => f.Kind)))
                    state.SaveHistory(new(record, scan, Analysis.WithFirstObserved(assessment, history)));
                return scan;
            });
        }
        finally { reporting = false; scanning = null; UpdateLabels(); }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();
    private async void Baseline_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || displayed is null || displayed.Snapshot.Id != freshScan || store is null)
        {
            Status.Text = "请先执行一次当前扫描，再明确确认建立基线。";
            return;
        }
        var s = displayed.Snapshot;
        if (s.Original.Coverage.State is ScanState.Cancelled or ScanState.Failed || s.Target.Coverage.State is ScanState.Cancelled or ScanState.Failed)
        {
            Status.Text = "失败或取消的扫描不能建立基线。";
            return;
        }
        if (s.Original.Coverage.State != ScanState.Complete || s.Target.Coverage.State != ScanState.Complete || !s.Original.Coverage.Stable || !s.Target.Coverage.Stable)
        {
            Status.Text = "扫描不完整或身份不稳定，不能建立或替换有效基线。";
            return;
        }
        if (!Confirm("建立基线", "已有基线会被替换。首次观察不能证明此前发生的变化。", "确认建立"))
            return;
        cancellation = new CancellationTokenSource();
        Busy(true);
        CancelButton.IsEnabled = false;
        try
        {
            await Task.Run(() => store.SaveBaseline(s));
            Status.Text = "基线已保存；再次扫描将与该观察比较。";
        }
        catch (Exception ex) { ShowError("基线保存失败。", ex); }
        finally { cancellation.Dispose(); cancellation = null; Busy(false); }
    }
    private async void Hash_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || displayed is not { } item || DifferenceGrid.SelectedItem is not FileDifference difference)
            return;
        cancellation = new CancellationTokenSource();
        Busy(true);
        try
        {
            var probe = new WindowsProbe();
            probe.ValidateStateBoundary(item.Record.OriginalPath, store!);
            probe.ValidateStateBoundary(item.Record.TargetPath, store!);
            bool reporting = true;
            var operation = cancellation;
            Progress.IsIndeterminate = false;
            var progress = new Progress<HashProgress>(p =>
            {
                if (!reporting || !ReferenceEquals(cancellation, operation) || operation.IsCancellationRequested)
                    return;
                Status.Text = $"读取 SHA-256 · {p.BytesRead:N0} / {p.TotalBytes:N0} 字节";
                Progress.Value = p.TotalBytes == 0 ? 0 : 100d * p.BytesRead / p.TotalBytes;
            });
            var result = await Task.Run(() => ContentVerifier.VerifyAsync(item.Record.OriginalPath, item.Record.TargetPath, difference, ContentVerifier.MaxFileBytes, cancellation.Token, progress));
            reporting = false;
            var check = new ContentCheck(difference.RelativePath, result, DateTimeOffset.UtcNow, item.Snapshot.Id, difference.Original, difference.Target);
            var checks = (item.ContentChecks ?? []).Where(x => !x.RelativePath.Equals(check.RelativePath, StringComparison.OrdinalIgnoreCase)).Append(check).ToArray();
            var findings = item.Assessment.Findings.Where(x => x.Kind != FindingKind.ContentFork).ToList();
            if (checks.Any(x => x.Result == DifferenceKind.HashDifferent))
            {
                findings.RemoveAll(x => x.Kind == FindingKind.Normal);
                findings.Add(new(FindingKind.ContentFork, check.ObservedAt, item.Record.OriginalPath, new("见扫描基线证据", "按需 SHA-256 检出不同内容", "限定文件在内容校验时读到的字节不同；不归因写入进程。"), ["活动文件未取得事务一致性快照"], "人工核实两个版本，勿自动删除或合并。"));
            }
            var updated = item with
            {
                ContentChecks = checks,
                Assessment = new(findings.ToArray())
            };
            await Task.Run(() => store!.SaveHistory(updated));
            selectedHistory = selectedHistory.Select(h => h.Snapshot.Id == updated.Snapshot.Id ? updated : h).ToArray();
            HistoryList.SelectionChanged -= History_Changed;
            HistoryList.ItemsSource = selectedHistory;
            HistoryList.SelectedItem = selectedHistory.FirstOrDefault(h => h.Snapshot.Id == updated.Snapshot.Id);
            HistoryList.SelectionChanged += History_Changed;
            await DisplayAsync(updated);
            await RefreshOverviewAsync();
            Status.Text = $"内容校验：{UserText.Difference(result)}（结果及校验时间已保存）";
        }
        catch (OperationCanceledException) { Status.Text = "内容校验已取消；未生成内容结论。"; }
        catch (Exception ex) { ShowError("校验失败。", ex); }
        finally { cancellation.Dispose(); cancellation = null; Progress.Value = 0; Busy(false); }
    }
    private void ExportJson_Click(object sender, RoutedEventArgs e) => Export(false);
    private void ExportHtml_Click(object sender, RoutedEventArgs e) => Export(true);
    private async void Export(bool html, Func<string, string>? selection = null)
    {
        if (displayed is not { } entry || cancellation is not null)
            return;
        var dialog = new SaveFileDialog { Filter = html ? "HTML 报告|*.html" : "JSON 报告|*.json", FileName = selection != null ? "DataDrift-selection" : "DataDrift-report" };
        if (dialog.ShowDialog(this) != true || cancellation != null || entry != displayed)
            return;
        cancellation = new CancellationTokenSource();
        Busy(true);
        CancelButton.IsEnabled = false;
        try
        {
            string path = Path.GetFullPath(dialog.FileName);
            string prefix = RedactPrefix.Text;
            string report = await Task.Run(() => selection != null ? selection(prefix) : html ? Reports.Html(entry, prefix) : Reports.Json(entry, prefix));
            // Check the destination after the potentially lengthy serialization, immediately before creating it.
            foreach (var record in records)
            {
                var probe = new WindowsProbe();
                foreach (var monitored in new[] { record.OriginalPath, record.TargetPath })
                    if (StateStore.ContainsPath(monitored, path) || probe.ResolveExistingAncestor(monitored) is { } actual && StateStore.ContainsPath(actual, path))
                        throw new IOException("报告不能写入被监测目录或其实际目标。");
            }
            if (StateStore.ContainsPath(store!.Root, path))
                throw new IOException("报告不能写入内部状态目录。");
            // Reject aliases through any existing reparse ancestor to keep exports out of monitored targets.
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir is not null; dir = dir.Parent)
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("报告导出路径不能经过重解析点。");
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("报告文件不能是链接。");
            // Never overwrite an existing file (it may be a hard link to user data).
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(output);
            await writer.WriteAsync(report);
            Status.Text = "报告已导出。";
        }
        catch (Exception ex) { ShowError("导出失败，请选择不存在的新文件名。", ex); }
        finally { cancellation.Dispose(); cancellation = null; Busy(false); }
    }
}
