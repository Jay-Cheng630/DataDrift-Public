using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DataDrift.Core;
using DataDrift.Windows;

internal static class Performance
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    public static async Task<int> RunAsync(string[] args)
    {
        string Option(string key, string fallback) => Array.IndexOf(args, key) is int i && i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        int count = int.Parse(Option("--count", "5000"));
        int runs = int.Parse(Option("--runs", "3"));
        string scenario = Option("--scenario", "junction");
        if (count is < 1 or > 100000 || runs is < 1 or > 5 || scenario is not ("junction" or "independent" or "nested"))
            throw new ArgumentException("Invalid benchmark parameters.");
        string parent = Path.GetFullPath(Environment.GetEnvironmentVariable("DATADRIFT_TEST_PARENT") ?? "artifacts/v0.2.0/performance");
        bool measureChanges = args.Contains("--measure-changes");
        if (measureChanges && (scenario != "junction" || runs != 3))
            throw new ArgumentException("Use --scenario junction --runs 3 to measure changes.");
        string root = Path.Combine(parent, scenario + "-" + count + (measureChanges ? "-" + Guid.NewGuid().ToString("N") : ""));
        string marker = Path.Combine(root, ".owner");
        if (!Directory.Exists(root))
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(marker, "DataDrift V0.2 comparison fixture");
            string target = Path.Combine(root, "target");
            Directory.CreateDirectory(target);
            for (int i = 0; i < count; i++)
            {
                string directory = scenario == "nested" ? Path.Combine(target, "group-" + i % 20, "layer") : target;
                Directory.CreateDirectory(directory);
                string file = Path.Combine(directory, $"file-{i:D5}.txt");
                File.WriteAllText(file, new string('x', 128));
                if (scenario == "nested" && i % 20 == 0 && !CreateHardLinkW(file + ".hard", file, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            string original = Path.Combine(root, "original");
            if (scenario == "independent")
            {
                Directory.CreateDirectory(original);
                foreach (string file in Directory.EnumerateFiles(target))
                    File.Copy(file, Path.Combine(original, Path.GetFileName(file)));
            }
            else
            {
                var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("/c");
                start.ArgumentList.Add("mklink");
                start.ArgumentList.Add("/J");
                start.ArgumentList.Add(original);
                start.ArgumentList.Add(target);
                using var process = Process.Start(start)!;
                process.WaitForExit();
                if (process.ExitCode != 0)
                    throw new IOException("Benchmark junction creation failed.");
            }
        }
        if (!File.Exists(marker) || File.ReadAllText(marker) != "DataDrift V0.2 comparison fixture" || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Fixture ownership invalid.");
        var measurements = new List<object>();
        for (int run = 0; run < runs; run++)
        {
            if (measureChanges && run == 2)
                File.AppendAllText(Path.Combine(root, "target", "file-00000.txt"), "x");
            var probe = new MeasuredProbe();
            var process = Process.GetCurrentProcess();
            TimeSpan cpu = process.TotalProcessorTime;
            var watch = Stopwatch.StartNew();
            var snapshot = await new Scanner(probe).ScanAsync(new(Guid.NewGuid(), "benchmark", Path.Combine(root, "original"), Path.Combine(root, "target")), null, default);
            watch.Stop();
            process.Refresh();
            if (snapshot.Original.Coverage.State != ScanState.Complete || snapshot.Target.Coverage.State != ScanState.Complete)
                throw new IOException("Benchmark coverage incomplete.");
            measurements.Add(new
            {
                Run = run + 1,
                ElapsedMs = watch.Elapsed.TotalMilliseconds,
                CPUms = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                PeakWorkingSet = process.PeakWorkingSet64,
                Original = snapshot.Original.Coverage,
                Target = snapshot.Target.Coverage,
                Calls = probe.Calls
            });
        }
        double? cancelMs = null;
        if (measureChanges)
        {
            using var cancel = new CancellationTokenSource();
            var task = new Scanner(new WindowsProbe()).ScanAsync(new(Guid.NewGuid(), "cancel",
                Path.Combine(root, "original"), Path.Combine(root, "target")), null, cancel.Token);
            await Task.Delay(150);
            var timer = Stopwatch.StartNew();
            cancel.Cancel();
            var result = await task;
            if (result.Original.Coverage.State == ScanState.Cancelled) cancelMs = timer.Elapsed.TotalMilliseconds;
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            cancelMs,
            Engine = typeof(Scanner).Assembly.GetName().Version?.ToString(),
            Count = count,
            Scenario = scenario,
            Runs = measurements,
            Cache = "Sequential same fixture; no cache flush, no cold-cache claim"
        }, StateStore.JsonOptions));
        return 0;
    }

    private sealed class MeasuredProbe : IFileSystemProbe
    {
        private readonly WindowsProbe inner = new();
        public Dictionary<string, double[]> Calls { get; } = [];
        private T Measure<T>(string name, Func<T> action)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                return action();
            }
            finally
            {
                if (!Calls.TryGetValue(name, out var row))
                    Calls[name] = row = [0, 0];
                row[0]++;
                row[1] += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        public DirectoryEndpoint Inspect(string p) => Measure("Inspect", () => inner.Inspect(p));
        public FileSystemIdentity? Identity(string p, bool follow) => Measure("Identity", () => inner.Identity(p, follow));
        public FileEntry ReadFile(string p, string relative) => Measure("ReadFile", () => inner.ReadFile(p, relative));
        public IDirectoryGuard GuardDirectory(string p, FileSystemIdentity expected, bool allowRootLink) => new Guard(this, Measure("GuardOpen", () => inner.GuardDirectory(p, expected, allowRootLink)));
        private sealed class Guard(MeasuredProbe owner, IDirectoryGuard inner) : IDirectoryGuard
        {
            public bool IsCurrent() => owner.Measure("GuardCurrent", inner.IsCurrent);
            public void Dispose() => inner.Dispose();
        }
    }
}
