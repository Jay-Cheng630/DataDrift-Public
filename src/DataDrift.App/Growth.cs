using System.IO;
using System.Windows;
using System.Windows.Controls;
using DataDrift.Core;
using DataDrift.Windows;

namespace DataDrift.App;

public partial class MainWindow
{
    private HistoryEntry? pinned;
    private SpaceComparison? comparison;
    private SpaceChange[] matching = [];
    private int comparisonVersion, filterVersion;

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (displayed is not { } item) return;
        pinned = item;
        PinLabel.Text = $"参照记录  {item.Snapshot.Finished.ToLocalTime():G}    请再选另一次扫描";
        UpdateControls();
    }

    private void ComparePinned_Click(object sender, RoutedEventArgs e)
    {
        GrowthReference.SelectedIndex = 2;
        Pages.SelectedItem = GrowthPage;
    }

    private void ResetGrowth()
    {
        comparisonVersion++;
        filterVersion++;
        comparison = null;
        matching = [];
        GrowthGrid.ItemsSource = null;
        GrowthSummary.Text = "选择有完整历史的登记，或先执行两次扫描。";
        GrowthEvidence.Text = GrowthCount.Text = GrowthPath.Text = "";
        Locate.IsEnabled = CopySummary.IsEnabled = GrowthExport.IsEnabled = false;
    }

    private void Growth_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && Pages.SelectedItem == GrowthPage) LoadGrowth();
    }

    private async void LoadGrowth()
    {
        ResetGrowth();
        if (displayed is not { } item || store == null) return;
        int version = comparisonVersion;
        var page = selectedHistory;
        var cursor = nextHistory;
        int reference = GrowthReference.SelectedIndex;
        bool target = GrowthSide.SelectedIndex == 1;
        var pair = pinned;
        GrowthSummary.Text = "正在比较记录…";
        try
        {
            var result = await Task.Run(() =>
            {
                var end = item.Snapshot;
                HistoryEntry? other = null;
                ScanSnapshot? start;
                if (reference == 1)
                {
                    var baseline = store.LoadBaseline(end.RecordId);
                    start = baseline?.ConfirmedAt <= end.Started ? baseline.Snapshot : null;
                }
                else
                {
                    if (reference == 2) other = pair;
                    else
                    {
                        while (true)
                        {
                            other = page.FirstOrDefault(h => h.Snapshot.Id != end.Id &&
                                h.Snapshot.Finished <= end.Started && Analysis.Reliable(h.Snapshot));
                            if (other != null || cursor == null || version != Volatile.Read(ref comparisonVersion)) break;
                            var older = store.LoadHistoryPage(end.RecordId, cursor);
                            page = older.Entries;
                            cursor = older.Next;
                        }
                    }
                    start = other?.Snapshot;
                }
                if (start == null) throw new InvalidOperationException(reference switch
                {
                    1 => "本次扫描之前没有有效基线。确认基线后，再扫描一次。",
                    2 => "在扫描历史中选择一条参照记录，再选择另一次扫描。",
                    _ => "没有更早的完整扫描。下次扫描后可以查看变化。"
                });
                if (start.Started > end.Started) (start, end) = (end, start);
                var changes = SpaceComparison.Between(start, end, target);
                string Findings(ScanSnapshot scan)
                {
                    var assessment = scan == item.Snapshot ? item.Assessment : other?.Assessment;
                    return assessment == null ? "基线" : string.Join("、", assessment.Findings.Select(f => UserText.Finding(f.Kind)));
                }
                var note = $"当时的判断　{Findings(start)} → {Findings(end)}";
                if (Analysis.SameObject(end.Original.Endpoint, end.Target.Endpoint))
                    note += "　两端指向同一目录，大小不能相加。";
                return (changes, note);
            });
            if (version != comparisonVersion) return;
            comparison = result.changes;
            GrowthSummary.Text = comparison.Summary;
            GrowthEvidence.Text = result.note;
            CopySummary.IsEnabled = true;
            FilterGrowth();
        }
        catch (Exception ex)
        {
            if (version == comparisonVersion) GrowthSummary.Text = ex.Message;
        }
    }

    private void GrowthFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) FilterGrowth();
    }

    private async void FilterGrowth()
    {
        if (comparison is not { } pair) return;
        int version = ++filterVersion;
        GrowthExport.IsEnabled = false;
        GrowthGrid.ItemsSource = null;
        var term = GrowthSearch.Text;
        var type = GrowthType.SelectedIndex > 0 ? (GrowthType.SelectedItem as ComboBoxItem)?.Content as string : null;
        int order = GrowthOrder.SelectedIndex;
        GrowthCount.Text = "筛选中…";
        if (GrowthSearch.IsKeyboardFocused) await Task.Delay(180);
        if (version != filterVersion) return;
        var items = await Task.Run(() =>
        {
            var query = pair.Changes.Where(x => (type == null || x.Kind == type) &&
                x.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase));
            return (order switch
            {
                1 => query.OrderBy(x => x.Delta),
                2 => query.OrderByDescending(x => x.After),
                3 => query.OrderByDescending(x => x.ModifiedUtc),
                4 => query.OrderBy(x => x.Kind),
                _ => query.OrderByDescending(x => x.Delta)
            }).ThenBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
        });
        if (version != filterVersion) return;
        matching = items;
        GrowthCount.Text = items.Length == 0 ? "没有匹配的变化" : $"显示 {Math.Min(2000, items.Length):N0} / {items.Length:N0}";
        GrowthGrid.ItemsSource = items.Take(2000).ToArray();
        GrowthExport.IsEnabled = true;
    }

    private void GrowthRow_Changed(object sender, SelectionChangedEventArgs e)
    {
        var row = GrowthGrid.SelectedItem as SpaceChange;
        GrowthPath.Text = row == null || comparison == null ? "" : Path.Combine(comparison.Root, row.RelativePath);
        Locate.IsEnabled = GrowthPath.Text.Length != 0;
    }

    private void Locate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (comparison == null || GrowthGrid.SelectedItem is not SpaceChange row) return;
            var path = row.Kind == "子目录" ? GrowthPath.Text : Path.GetDirectoryName(GrowthPath.Text)!;
            var probe = new WindowsProbe();
            var root = probe.Inspect(comparison.Root);
            if (root.ResolvedPath == null || root.Identity == null ||
                probe.ResolvedLocalPath(path) is not { } actual || !StateStore.ContainsPath(root.ResolvedPath, actual) ||
                !Directory.Exists(actual)) throw new IOException("所在目录已不存在或路径无法核实。");
            var open = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            open.ArgumentList.Add(actual);
            System.Diagnostics.Process.Start(open)?.Dispose();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void CopySummary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText($"{Selected?.Name} · {(GrowthSide.SelectedIndex == 0 ? "原目录" : "目标目录")}\n{GrowthSummary.Text}\n{GrowthEvidence.Text}");
            Status.Text = "已复制对比摘要";
        }
        catch (System.Runtime.InteropServices.COMException) { Status.Text = "剪贴板正忙，请重试。"; }
    }

    private void GrowthExport_Click(object sender, RoutedEventArgs e)
    {
        if (comparison is not { } pair) return;
        var report = new { Version = ProductInfo.Version, pair.From, pair.To, pair.Root, pair.Summary,
            Evidence = GrowthEvidence.Text, Search = GrowthSearch.Text, Type = GrowthType.Text,
            Note = "去重逻辑字节，子目录只统计直属文件，不能与文件行相加。实际分配空间未知。", Rows = matching };
        Export(false, prefix => Reports.RedactedJson(report, prefix));
    }

    private void FilterExport_Click(object sender, RoutedEventArgs e)
    {
        if (displayed == null) return;
        var report = new { Version = ProductInfo.Version, displayed.Snapshot.Id, Search = Search.Text,
            Type = Kinds.Text, Order = SortBy.Text, Rows = filtered };
        Export(false, prefix => Reports.RedactedJson(report, prefix));
    }
}
