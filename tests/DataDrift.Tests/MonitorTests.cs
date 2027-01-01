using DataDrift.Core;
using DataDrift.Windows;
using System.Security.Cryptography;

internal static class MonitorTests
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var original = Directory.CreateDirectory(Path.Combine(root, "观察")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "目标")).FullName;
        var state = new StateStore(Path.Combine(root, "watch-state"));
        var record = new MigrationRecord(Guid.NewGuid(), "test", original, target);
        state.SaveRecords([record]);
        check(!state.LoadRecords().Single().AutoMonitor, "monitoring defaults off");
        state.SaveRecords([record with { AutoMonitor = true, Paused = true }]);
        check(state.LoadRecords().Single() is { AutoMonitor: true, Paused: true }, "monitor opt-in survives pause and restart");

        using var monitor = new ChangeMonitor();
        var now = DateTimeOffset.UtcNow;
        check(monitor.Take(now) && !monitor.Take(now.AddMinutes(14)) && monitor.Take(now.AddMinutes(15)),
            "startup and periodic verification even without events");
        now = now.AddMinutes(16);
        for (int i = 0; i < 10000; i++) monitor.Signal(now);
        check(!monitor.Take(now.AddSeconds(1)) && monitor.Take(now.AddSeconds(4)) && !monitor.Take(now.AddSeconds(5)),
            "duplicate notifications collapse into one verification");
        monitor.Signal(now.AddMinutes(1), true);
        check(monitor.Degraded && monitor.Take(now.AddMinutes(2)), "simulated overflow forces rescan");
        monitor.Watch(record, state);
        check(!monitor.Degraded, "native listeners recover after overflow");

        using var live = new ChangeMonitor();
        live.Watch(record, state);
        live.Take(DateTimeOffset.UtcNow);
        var scanner = new Scanner(new WindowsProbe(), state.Root);
        var before = await scanner.ScanAsync(record, null, default);
        var file = Path.Combine(original, "文档.txt");
        for (int i = 0; i < 100; i++) File.AppendAllText(file, "a");
        var hash = SHA256.HashData(File.ReadAllBytes(file));
        bool observed = false;
        for (int i = 0; i < 40 && !observed; i++)
        {
            await Task.Delay(50);
            observed = live.Take(DateTimeOffset.UtcNow.AddMinutes(1));
        }
        check(observed, "real filesystem burst scheduled verification before periodic deadline");
        var after = await scanner.ScanAsync(record, null, default);
        var repeat = await scanner.ScanAsync(record, null, default);
        check(Analysis.Unchanged(after, repeat) && !Analysis.Unchanged(before, after),
            "quiet checks suppress only unchanged complete metadata");
        check(hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(file))), "watch and rescan preserve monitored bytes");
        var diff = SpaceComparison.Between(before, after, false);
        check(diff.Changes.Single() is { Kind: "新增", Delta: 100 }, "measured new file growth");
        var first = after.Original.Files.Single();
        var alias = first with { RelativePath = @"folder\alias.txt" };
        var links = repeat with { Original = repeat.Original with { Files = [alias, first] } };
        var duplicate = SpaceComparison.Between(after, links, false);
        check(duplicate.Changes.Single().Delta == 0, "second hard-link name contributes no extra bytes");
        foreach (var invalid in new[]
        {
            repeat with { RecordId = Guid.NewGuid() },
            repeat with { Original = repeat.Original with { Endpoint = repeat.Target.Endpoint } },
            repeat with { Original = repeat.Original with { Coverage = repeat.Original.Coverage with { Stable = false } } }
        })
        {
            try { SpaceComparison.Between(after, invalid, false); check(false, "incompatible history rejected"); }
            catch (InvalidOperationException) { check(true, "incompatible history rejected"); }
        }
        var redacted = Reports.RedactedJson(diff, original);
        check(!redacted.Contains("观察") && !redacted.Contains("DataDrift-tests-") &&
            System.Text.Json.JsonDocument.Parse(redacted).RootElement.GetProperty("Root").GetString() == "[隐藏前缀]",
            "comparison export redacts root");
        var originalId = after.Original.Endpoint.Identity;
        var stored = new HistoryEntry(record, after, Analysis.Assess(after, null));
        state.SaveHistory(stored);
        state.SaveBaseline(after);
        var baseline = state.LoadBaseline(record.Id)!;
        for (int i = 1; i < 25; i++)
        {
            var snapshot = after with { Id = Guid.NewGuid(), Started = after.Started.AddMinutes(i),
                Finished = after.Finished.AddMinutes(i) };
            state.SaveHistory(stored with { Snapshot = snapshot });
        }
        var page = state.LoadHistoryPage(record.Id);
        var oldest = state.LoadHistoryPage(record.Id, page.Next).Entries.Last();
        check(page.Entries.Length == 20 && oldest.Snapshot.Id == after.Id &&
            SpaceComparison.Between(oldest.Snapshot, page.Entries.First().Snapshot, false).Changes.Length == 0,
            "comparison across a history page boundary");
        check(baseline.Snapshot.Original.Endpoint.Identity == originalId &&
            baseline.Snapshot.Id == state.LoadBaseline(record.Id)!.Snapshot.Id, "history writes keep the baseline");
        live.Dispose();
        monitor.Dispose();
        Directory.Move(original, original + "-old");
        var missing = await scanner.ScanAsync(record, null, default);
        check(!Analysis.Reliable(missing) && !Analysis.Unchanged(missing, missing), "missing endpoint never reused as complete");
        Directory.CreateDirectory(original);
        var rebuilt = await scanner.ScanAsync(record, null, default);
        check(Analysis.Reliable(rebuilt) && !Analysis.Unchanged(after, rebuilt), "recreated endpoint invalidates previous observation");
    }
}
