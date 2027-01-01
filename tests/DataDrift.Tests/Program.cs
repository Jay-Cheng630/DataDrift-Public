using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using DataDrift.Core;
using DataDrift.Windows;
using Microsoft.Win32.SafeHandles;

// Dependency-free executable risk tests. Nonzero exit code means failure.
internal static class Program
{
    private sealed class MutatingProbe(string path) : IFileSystemProbe
    {
        private readonly WindowsProbe inner = new(); private bool changed;
        public DirectoryEndpoint Inspect(string p) => inner.Inspect(p);
        public FileSystemIdentity? Identity(string p, bool follow) => inner.Identity(p, follow);
        public IDirectoryGuard GuardDirectory(string p, FileSystemIdentity expected, bool allowRootLink) => inner.GuardDirectory(p, expected, allowRootLink);
        public FileEntry ReadFile(string p, string relative)
        {
            var result = inner.ReadFile(p, relative);
            if (!changed && p == path)
            {
                changed = true;
                File.AppendAllText(p, "concurrent-change");
            }
            return result;
        }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint control, byte[] input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
    private static int failures, passes, skips;
    private static string root = "";
    private static void Check(bool condition, string label)
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {label}");
        if (!condition)
            failures++;
        else
            passes++;
    }
    private static string Dir(string name)
    {
        var p = Path.Combine(root, name);
        Directory.CreateDirectory(p);
        return p;
    }
    internal static void Junction(string path, string target)
    {
        Directory.CreateDirectory(path);
        using var h = CreateFileW(path, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, $"CreateFileW junction Win32={code}");
        }
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target), print = Encoding.Unicode.GetBytes(target);
        byte[] data = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(data, 0);
        BitConverter.GetBytes((ushort)(data.Length - 8)).CopyTo(data, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(data, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(data, 12);
        BitConverter.GetBytes((ushort)print.Length).CopyTo(data, 14);
        substitute.CopyTo(data, 16);
        print.CopyTo(data, 18 + substitute.Length);
        if (!DeviceIoControl(h, 0x000900A4, data, (uint)data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            int code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, $"DeviceIoControl FSCTL_SET_REPARSE_POINT Win32={code}");
        }
    }
    private static void Cleanup(string path)
    {
        // Called only after root ownership checks below. Never recurse into reparse points.
        foreach (string p in Directory.EnumerateFileSystemEntries(path))
        {
            var attrs = File.GetAttributes(p);
            if ((attrs & FileAttributes.Directory) != 0)
            {
                if ((attrs & FileAttributes.ReparsePoint) == 0)
                    Cleanup(p);
                Directory.Delete(p, false);
            }
            else
                File.Delete(p);
        }
    }
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--self-test-failure"))
        {
            Check(false, "intentional exit-code contract check");
            return 1;
        }
        if (args.Contains("--benchmark"))
            return await Performance.RunAsync(args);
        string testParent = Path.GetFullPath(Environment.GetEnvironmentVariable("DATADRIFT_TEST_PARENT") ?? Path.GetTempPath());
        root = Path.Combine(testParent, "DataDrift-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string marker = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(root, ".owner"), marker);
        Console.WriteLine("Dedicated test root: " + root);
        Console.WriteLine($"Filesystem={new DriveInfo(Path.GetPathRoot(root)!).DriveFormat}; writable=True; Process64Bit={Environment.Is64BitProcess}");
        try
        {
            var probe = new WindowsProbe();
            var scanner = new Scanner(probe);
            string a = Dir("原目录 & 测试"), b = Dir("目标"), state = Dir("state");
            var record = new MigrationRecord(Guid.NewGuid(), "真实临时目录测试", a, b);
            Check(probe.Inspect(a).Kind == EndpointKind.Directory, "ordinary directory");
            Check(probe.Inspect(Path.Combine(root, "missing")).Kind == EndpointKind.Missing, "missing directory");
            var empty = await scanner.ScanAsync(record, null, default);
            Check(empty.Original.Files.Length == 0 && empty.Original.Coverage.State == ScanState.Complete, "empty directory complete");
            File.WriteAllText(Path.Combine(a, "same.txt"), "AAAA");
            File.WriteAllText(Path.Combine(b, "same.txt"), "BBBB");
            var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(a, "same.txt"), time);
            File.SetLastWriteTimeUtc(Path.Combine(b, "same.txt"), time);
            File.WriteAllText(Path.Combine(a, "only-a.txt"), "a");
            File.WriteAllText(Path.Combine(b, "only-b.txt"), "b");
            var scan = await scanner.ScanAsync(record, null, default);
            var diff = Analysis.Compare(scan);
            string changingDir = Dir("changing"), changingFile = Path.Combine(changingDir, "data.txt");
            File.WriteAllText(changingFile, "before");
            var movingRecord = record with
            {
                Id = Guid.NewGuid(),
                OriginalPath = changingDir
            };
            var changingScan = await new Scanner(new MutatingProbe(changingFile)).ScanAsync(movingRecord, null, default);
            Check(!changingScan.Original.Coverage.Stable && changingScan.Original.Coverage.State != ScanState.Complete && changingScan.Original.Files.Length == 0, "real file changes during scan invalidate endpoint");
            using (var guard = probe.GuardDirectory(changingDir, probe.Identity(changingDir, true)!, false))
            {
                try
                {
                    Directory.Move(changingDir, changingDir + "-renamed");
                    Check(!guard.IsCurrent(), "real directory rename detected by guard");
                }
                catch (IOException) { Check(guard.IsCurrent(), "directory rename prevented while guarded"); }
            }
            Check(diff.Any(x => x.Kind == DifferenceKind.OriginalOnly) && diff.Any(x => x.Kind == DifferenceKind.TargetOnly), "both sides unique paths");
            var same = diff.Single(x => x.RelativePath == "same.txt");
            Check(same.Kind == DifferenceKind.MetadataEqual, "same-size metadata is not content proof");
            Check(await ContentVerifier.VerifyAsync(a, b, same, 1024, default) == DifferenceKind.HashDifferent, "same-size different content SHA-256");
            File.WriteAllText(Path.Combine(b, "same.txt"), "AAAA");
            File.SetLastWriteTimeUtc(Path.Combine(b, "same.txt"), time);
            Check(await ContentVerifier.VerifyAsync(a, b, same, 1024, default) == DifferenceKind.HashEqual, "SHA-256 equal content");
            Check(await ContentVerifier.VerifyAsync(a, b, same, 1, default) == DifferenceKind.Unverifiable, "hash size bound");
            using (var writer = new FileStream(Path.Combine(a, "same.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                Check(await ContentVerifier.VerifyAsync(a, b, same, 1024, default) == DifferenceKind.Unverifiable, "active writer prevents stable content conclusion");
            File.AppendAllText(Path.Combine(a, "same.txt"), "changed");
            Check(await ContentVerifier.VerifyAsync(a, b, same, 1024, default) == DifferenceKind.Unverifiable, "changed since scan is unstable");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var cancelled = await scanner.ScanAsync(record, null, cancel.Token);
            Check(cancelled.Original.Coverage.State == ScanState.Cancelled, "cancelled scan preserved");
            var store = new StateStore(state);
            store.SaveRecords([record]);
            store.SaveBaseline(scan);
            store.SaveHistory(new(record, scan, Analysis.Assess(scan, null)));
            var syntheticBase = scan with
            {
                Original = scan.Original with
                {
                    Endpoint = scan.Original.Endpoint with
                    {
                        Kind = EndpointKind.Junction,
                        LinkTarget = "old",
                        Identity = scan.Target.Endpoint.Identity
                    }
                }
            };
            var changedSynthetic = scan with
            {
                Finished = scan.Finished.AddMinutes(1),
                Original = scan.Original with
                {
                    Endpoint = scan.Original.Endpoint with
                    {
                        Kind = EndpointKind.Junction,
                        LinkTarget = "new"
                    }
                }
            };
            Check(Analysis.Assess(changedSynthetic, new(syntheticBase, DateTimeOffset.UtcNow)).Findings.Any(x => x.Kind == FindingKind.LinkTargetChanged), "synthetic target-change decision (not native integration)");
            var replacedSynthetic = Analysis.Assess(scan, new(syntheticBase, DateTimeOffset.UtcNow));
            Check(replacedSynthetic.Findings.Any(x => x.Kind == FindingKind.OriginalRecreated) && replacedSynthetic.Findings.Any(x => x.Kind == FindingKind.SuspectedBackflow), "synthetic independent-original decision (not native integration)");
            var repeated = Analysis.WithFirstObserved(Analysis.Assess(changedSynthetic, null), [new(record, scan, Analysis.Assess(scan, null))]);
            Check(repeated.Findings.First(x => x.Kind == FindingKind.NoBaseline).FirstObservedAt == scan.Finished, "first observation retained across scans");
            store.SaveHistory(new(record, cancelled, Analysis.Assess(cancelled, store.LoadBaseline(record.Id))));
            Check(store.LoadBaseline(record.Id)!.Snapshot.Id == scan.Id, "cancel does not replace baseline");
            try
            {
                store.SaveBaseline(cancelled);
                Check(false, "cancelled baseline rejected at storage boundary");
            }
            catch (InvalidOperationException) { Check(true, "cancelled baseline rejected at storage boundary"); }
            var unstable = scan with
            {
                Original = scan.Original with
                {
                    Coverage = scan.Original.Coverage with
                    {
                        Stable = false
                    }
                }
            };
            try
            {
                store.SaveBaseline(unstable);
                Check(false, "unstable baseline rejected");
            }
            catch (InvalidOperationException) { Check(true, "unstable baseline rejected"); }
            Check(!Analysis.Assess(unstable, new(syntheticBase, DateTimeOffset.UtcNow)).Findings.Any(f => f.Kind == FindingKind.SuspectedBackflow), "unstable identity suppresses definitive drift");
            var invalidBaseline = new BaselineSnapshot(unstable, DateTimeOffset.UtcNow);
            Check(Analysis.Assess(scan, invalidBaseline).Findings.Any(f => f.Kind == FindingKind.NoBaseline), "incomplete old baseline is not treated as valid");
            var mismatch = scan with
            {
                Original = scan.Original with
                {
                    Endpoint = scan.Original.Endpoint with
                    {
                        Kind = EndpointKind.Junction,
                        LinkTarget = "different"
                    }
                }
            };
            Check(Analysis.Assess(mismatch, null).Findings.Any(f => f.Kind == FindingKind.LinkTargetChanged), "current wrong junction target needs no historical speculation");
            Check(store.LoadHistory(record.Id).Length == 2, "history roundtrip");
            store.SaveRecords([]);
            Check(store.LoadHistory(record.Id, 1).Length == 1, "history load bounded by count");
            using (store.AcquireSession())
            {
                try
                {
                    using var secondSession = store.AcquireSession();
                    Check(false, "state session lock");
                }
                catch (IOException) { Check(true, "state session lock"); }
            }
            Check(Directory.Exists(a) && File.Exists(Path.Combine(a, "same.txt")), "remove record leaves actual data");
            var report = new HistoryEntry(record with
            {
                Name = "<script>alert('x')</script>"
            }, scan, Analysis.Assess(scan, null));
            Check(!Reports.Html(report).Contains("<script>"), "HTML untrusted text encoded");
            Check(!Reports.Json(report, root).Contains(root.Replace("\\", "\\\\")), "report prefix redaction");
            var verifiedReport = report with
            {
                ContentChecks = [new("same.txt", DifferenceKind.HashDifferent, DateTimeOffset.UtcNow, scan.Id, same.Original, same.Target)]
            };
            Check(Analysis.Compare(scan, verifiedReport.ContentChecks).Single(x => x.RelativePath == "same.txt").Kind == DifferenceKind.HashDifferent, "report and UI use the same hash-aware comparison");
            Check(Reports.Html(verifiedReport).Contains("<table>") && Reports.Html(verifiedReport).Contains("HashDifferent"), "offline HTML presents structured evidence and hash result");
            var future = scan with
            {
                SchemaVersion = 99
            };
            File.WriteAllText(Path.Combine(state, $"baseline-{record.Id:N}.json"), System.Text.Json.JsonSerializer.Serialize(new BaselineSnapshot(future, DateTimeOffset.UtcNow), StateStore.JsonOptions));
            try
            {
                store.LoadBaseline(record.Id);
                Check(false, "future schema rejected");
            }
            catch (InvalidDataException) { Check(true, "future schema rejected without rewrite"); }
            File.WriteAllText(Path.Combine(state, "records.json"), "broken json");
            try
            {
                store.LoadRecords();
                Check(false, "corruption detected");
            }
            catch (System.Text.Json.JsonException) { Check(true, "corruption detected without overwrite"); }
            string hard = Path.Combine(a, "hard.txt");
            if (CreateHardLinkW(hard, Path.Combine(a, "only-a.txt"), IntPtr.Zero))
            {
                var hs = await scanner.ScanAsync(record, null, default);
                Check(hs.Original.Coverage.UniqueLogicalBytes < hs.Original.Coverage.LogicalBytes, "hardlink dedup logical bytes");
            }
            else
            {
                skips++;
                Console.WriteLine("SKIP hardlink: Win32 " + Marshal.GetLastWin32Error());
            }
            int junctionChecks = 0;
            void JunctionCheck(bool condition, string label)
            {
                junctionChecks++;
                Check(condition, label);
            }
            try
            {
                string link = Path.Combine(root, "junction");
                Junction(link, b);
                var linked = record with
                {
                    Id = Guid.NewGuid(),
                    OriginalPath = link
                };
                var baseline = await scanner.ScanAsync(linked, null, default);
                JunctionCheck(probe.Inspect(link).Kind == EndpointKind.Junction && Analysis.SameObject(baseline.Original.Endpoint, baseline.Target.Endpoint) && baseline.Original.Coverage.State == ScanState.Complete, "real junction same identity and complete scan");
                string second = Path.Combine(root, "second");
                Junction(second, link);
                JunctionCheck(probe.Identity(second, true) == probe.Identity(b, true), "multi-level junction identity");
                // Remove only the test link itself; never recursive.
                Directory.Delete(link, false);
                Junction(link, a);
                var changed = await scanner.ScanAsync(linked, null, default);
                JunctionCheck(Analysis.Assess(changed, new(baseline, DateTimeOffset.UtcNow)).Findings.Any(x => x.Kind == FindingKind.LinkTargetChanged), "junction target change");
                Directory.Delete(link, false);
                Directory.CreateDirectory(link);
                File.WriteAllText(Path.Combine(link, "new.txt"), "independent");
                var replaced = await scanner.ScanAsync(linked, null, default);
                var assessment = Analysis.Assess(replaced, new(baseline, DateTimeOffset.UtcNow));
                JunctionCheck(assessment.Findings.Any(x => x.Kind == FindingKind.OriginalRecreated) && assessment.Findings.Any(x => x.Kind == FindingKind.SuspectedBackflow), "junction replaced with independent files");
                File.AppendAllText(Path.Combine(link, "new.txt"), " growth");
                var grown = await scanner.ScanAsync(linked, null, default);
                JunctionCheck(Analysis.Assess(grown, new(baseline, DateTimeOffset.UtcNow), replaced).Findings.Any(x => x.Kind == FindingKind.IndependentGrowth), "observed independent growth");
                string broken = Path.Combine(root, "broken");
                Junction(broken, Path.Combine(root, "absent"));
                JunctionCheck(probe.Inspect(broken).Kind == EndpointKind.Junction && probe.Inspect(broken).Identity is null, "broken junction");
                string loopA = Path.Combine(root, "loop-a"), loopB = Path.Combine(root, "loop-b");
                Junction(loopA, loopB);
                Junction(loopB, loopA);
                JunctionCheck(probe.Identity(loopA, true) is null, "loop fails safely");
                Junction(Path.Combine(a, "nested-link"), b);
                var skipped = await scanner.ScanAsync(record, null, default);
                JunctionCheck(skipped.Original.Coverage.State == ScanState.Incomplete && !skipped.Original.Files.Any(x => x.RelativePath.StartsWith("nested-link")), "nested reparse skipped");
            }
            catch (Win32Exception ex) { skips += 8 - junctionChecks; Console.WriteLine($"SKIP {8 - junctionChecks} remaining junction cases: {ex.Message}; NativeErrorCode={ex.NativeErrorCode}"); }
            var denied = new DirectoryInfo(Dir("acl-denied"));
            string? originalSddl = null;
            try
            {
                originalSddl = denied.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                var restricted = denied.GetAccessControl();
                restricted.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes, AccessControlType.Deny));
                denied.SetAccessControl(restricted);
                var deniedScan = await scanner.ScanAsync(record with
                {
                    OriginalPath = denied.FullName
                }, null, default);
                Check(deniedScan.Original.Coverage.State != ScanState.Complete, "ACL denial yields incomplete or unknown");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
            {
                skips++;
                Console.WriteLine("SKIP ACL denial: " + ex.Message);
            }
            finally
            {
                if (originalSddl is not null)
                {
                    var restore = new DirectorySecurity();
                    restore.SetSecurityDescriptorSddlForm(originalSddl, AccessControlSections.Access);
                    denied.SetAccessControl(restore);
                }
            }
            V02Regression.Run(root, Check);
            await MonitorTests.RunAsync(root, Check);
            await V02Integration.RunAsync(root, Check, reason => { skips++; Console.WriteLine("SKIP " + reason); });
            Console.WriteLine("NOT EXECUTED by this invocation: cloud placeholders, GUI end-to-end, adversarial same-size mutation, performance, unknown schema migration.");
        }
        catch (Exception ex) { failures++; Console.WriteLine("FAIL unhandled: " + ex); }
        finally
        {
            string expectedParent = Path.TrimEndingDirectorySeparator(testParent);
            if (Path.GetDirectoryName(root) == expectedParent && Path.GetFileName(root).StartsWith("DataDrift-tests-") && File.ReadAllText(Path.Combine(root, ".owner")) == marker && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0)
            {
                Cleanup(root);
                Directory.Delete(root, false);
            }
            else
                Console.WriteLine("Cleanup refused; ownership not verified.");
        }
        Console.WriteLine($"SUMMARY PASS={passes} FAIL={failures} SKIP={skips}");
        return failures == 0 ? 0 : 1;
    }
}
