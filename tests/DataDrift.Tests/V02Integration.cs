using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DataDrift.Core;
using DataDrift.Windows;
using Microsoft.Win32.SafeHandles;

internal static class V02Integration
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref uint flags, uint size);
    private sealed class ImmediateProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    public static async Task RunAsync(string root, Action<bool, string> check, Action<string> skip)
    {
        string a = Path.Combine(root, "v02-original"), b = Path.Combine(root, "v02-target");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        string large = Path.Combine(a, "large.bin");
        using (var stream = File.Create(large))
        {
            byte[] buffer = new byte[65536];
            for (int i = 0; i < 512; i++)
                stream.Write(buffer);
        }
        File.Copy(large, Path.Combine(b, "large.bin"));
        var probe = new WindowsProbe();
        var record = new MigrationRecord(Guid.NewGuid(), "V0.2 risk tests", a, b);
        var scanner = new Scanner(probe);
        var scan = await scanner.ScanAsync(record, null, default);
        var difference = Analysis.Compare(scan).Single();
        var report = new HistoryEntry(record, scan, Analysis.Assess(scan, null));
        string redacted = Reports.Json(report, a + "\n" + b);
        check(!redacted.Contains(a.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase)
            && !redacted.Contains(b.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase),
            "multiple report prefixes are redacted consistently");
        var updates = new List<HashProgress>();
        var result = await ContentVerifier.VerifyAsync(a, b, difference, ContentVerifier.MaxFileBytes, default,
            new ImmediateProgress<HashProgress>(updates.Add));
        check(result == DifferenceKind.HashEqual && updates.Last().BytesRead == 64L * 1024 * 1024,
            "32 MiB per-side streaming hash with actual byte progress");
        using var cancellation = new CancellationTokenSource();
        try
        {
            await ContentVerifier.VerifyAsync(a, b, difference, ContentVerifier.MaxFileBytes, cancellation.Token,
                new ImmediateProgress<HashProgress>(p => { if (p.BytesRead > 0) cancellation.Cancel(); }));
            check(false, "mid-read hash cancellation produces no content conclusion");
        }
        catch (OperationCanceledException) { check(true, "mid-read hash cancellation produces no content conclusion"); }
        check(scan.Original.Endpoint.Identity?.Id128?.Length == 32 && scan.Original.Endpoint.Identity.Volume128 is not null,
            "native NTFS FileIdInfo 128-bit query (not ReFS verification)");

        var checkFromAnotherScan = new ContentCheck(difference.RelativePath, DifferenceKind.HashEqual, DateTimeOffset.UtcNow,
            Guid.NewGuid(), difference.Original, difference.Target);
        check(Analysis.Compare(scan, [checkFromAnotherScan]).Single().Kind == DifferenceKind.Unverifiable,
            "hash evidence from another snapshot is not reused");
        var store = new StateStore(Path.Combine(root, "v02-state"));
        for (int i = 0; i < 45; i++)
        {
            var snapshot = scan with
            {
                Id = Guid.NewGuid(),
                Started = DateTimeOffset.UnixEpoch.AddMinutes(i)
            };
            store.SaveHistory(new(record, snapshot, Analysis.Assess(snapshot, null)));
        }
        var first = store.LoadHistoryPage(record.Id);
        var second = store.LoadHistoryPage(record.Id, first.Next);
        var last = store.LoadHistoryPage(record.Id, second.Next);
        check(first.Entries.Length == 20 && second.Entries.Length == 20 && last.Entries.Length == 5 && last.Next is null
            && first.Entries.Concat(second.Entries).Concat(last.Entries).Select(e => e.Snapshot.Id).Distinct().Count() == 45,
            "three bounded history pages have no missing or duplicate scan identities");
        string oldFile = Directory.EnumerateFiles(store.Root, $"scan-{record.Id:N}-*.json").First();
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(1));
        check(store.LoadHistory(record.Id, 1).Single().Snapshot.Started == DateTimeOffset.UnixEpoch.AddMinutes(44),
            "history sorting ignores file modification time");
        string alias = Path.Combine(root, "state-alias");
        Program.Junction(alias, store.Root);
        try
        {
            probe.ValidateStateBoundary(Path.Combine(alias, "missing-child"), store);
            check(false, "missing path through junction cannot alias internal state");
        }
        catch (IOException) { check(true, "missing path through junction cannot alias internal state"); }
        var deniedStateScan = await new Scanner(probe, store.Root).ScanAsync(record with
        {
            OriginalPath = alias
        }, null, default);
        check(!Analysis.Complete(deniedStateScan.Original) && deniedStateScan.Original.Files.Length == 0,
            "scanner excludes resolved internal-state alias");
        string link = Path.Combine(root, "shared-link");
        Program.Junction(link, b);
        var shared = await scanner.ScanAsync(record with
        {
            OriginalPath = link
        }, null, default);
        check(shared.Target.SharedWithOriginal && ReferenceEquals(shared.Original.Files, shared.Target.Files)
            && Analysis.Complete(shared.Original) && Analysis.Complete(shared.Target),
            "real same-object junction shares only the current guarded observation");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        var cancelled = await scanner.ScanAsync(record with
        {
            OriginalPath = link
        }, null, stopped.Token);
        check(cancelled.Original.Coverage.State == ScanState.Cancelled && cancelled.Target.Coverage.State == ScanState.Cancelled,
            "shared observation never turns cancellation into complete coverage");

        string longRoot = Path.Combine(root, "long-path");
        string longDirectory = longRoot;
        for (int i = 0; i < 5; i++)
            longDirectory = Path.Combine(longDirectory, new string('d', 60));
        Directory.CreateDirectory(longDirectory);
        File.WriteAllText(Path.Combine(longDirectory, "Unicode-文件.txt"), "long local path");
        var longScan = await scanner.ScanAsync(record with
        {
            OriginalPath = longRoot
        }, null, default);
        check(Analysis.Complete(longScan.Original) && longScan.Original.Files.Length == 1
            && Path.Combine(longRoot, longScan.Original.Files[0].RelativePath).Length > 260,
            "real Unicode local path longer than MAX_PATH");

        string legacyRoot = Path.Combine(root, "legacy-state");
        Directory.CreateDirectory(legacyRoot);
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-v0.1.0");
        foreach (string file in Directory.EnumerateFiles(fixture, "*.json"))
            File.Copy(file, Path.Combine(legacyRoot, Path.GetFileName(file)));
        var beforeLegacy = Directory.EnumerateFiles(legacyRoot).ToDictionary(f => Path.GetFileName(f)!,
            f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        var legacyStore = new StateStore(legacyRoot);
        var legacyRecord = legacyStore.LoadRecords().Single();
        var legacyBaseline = legacyStore.LoadBaseline(legacyRecord.Id)!;
        var legacyHistory = legacyStore.LoadHistory(legacyRecord.Id).Single();
        check(legacyBaseline.Snapshot.SchemaVersion == 1 && legacyBaseline.Snapshot.Original.Endpoint.Identity?.Id128 is null
            && legacyHistory.Snapshot.Id == legacyBaseline.Snapshot.Id,
            "actual V0.1.0 assembly-generated records, baseline and history remain readable");
        bool unchangedLegacy = beforeLegacy.All(p =>
            p.Value == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(legacyRoot, p.Key!)))));
        check(unchangedLegacy,
            "loading legacy state does not rewrite original bytes");
        legacyStore.SaveRecords([legacyRecord with { Name = "renamed legacy record" }]);
        check(legacyStore.LoadHistory(legacyRecord.Id).Single().Snapshot.Id == legacyHistory.Snapshot.Id,
            "renaming a legacy registration retains its history identity");

        string sensitive = Path.Combine(root, "case-sensitive");
        Directory.CreateDirectory(sensitive);
        using (var handle = CreateFileW(sensitive, 0x180, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
        {
            uint flags = 1;
            if (!handle.IsInvalid && SetFileInformationByHandle(handle, 23, ref flags, 4))
            {
                File.WriteAllText(Path.Combine(sensitive, "Case.txt"), "one");
                File.WriteAllText(Path.Combine(sensitive, "case.txt"), "two");
                var snapshot = await scanner.ScanAsync(record with
                {
                    OriginalPath = sensitive
                }, null, default);
                check(!Analysis.Complete(snapshot.Original), "native case-sensitive directory is explicitly incomplete");
            }
            else
                skip("native case-sensitive directory setup: Win32=" + Marshal.GetLastWin32Error());
        }
        try
        {
            string symbolic = Path.Combine(root, "symbolic");
            Directory.CreateSymbolicLink(symbolic, b);
            check(probe.Inspect(symbolic).Kind == EndpointKind.SymbolicLink && probe.Identity(symbolic, true) == probe.Identity(b, true),
                "native symbolic link identity");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            skip("native symbolic link setup: " + ex.Message);
        }
    }
}
