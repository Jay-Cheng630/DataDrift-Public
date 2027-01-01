using System.Text.Json;
using DataDrift.Core;

internal static class V02Regression
{
    public static void Run(string root, Action<bool, string> check)
    {
        var a = new DirectoryEndpoint(Path.Combine(root, "a"), EndpointKind.Directory, Identity: new(1, 1));
        var b = new DirectoryEndpoint(Path.Combine(root, "b"), EndpointKind.Directory, Identity: new(1, 2));
        var complete = new ScanCoverage(ScanState.Complete, 1, 1, 1, []);
        var file = new FileEntry("item.txt", 1, DateTime.UnixEpoch, FileAttributes.Normal, new(1, 3));
        var record = new MigrationRecord(Guid.NewGuid(), "regression", a.Path, b.Path);
        var baseline = new ScanSnapshot(1, Guid.NewGuid(), record.Id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new(a with
            {
                Kind = EndpointKind.Junction,
                Identity = b.Identity
            }, [file], complete), new(b, [file], complete));
        var current = baseline with
        {
            Id = Guid.NewGuid(),
            Original = new(a, [file], complete with
            {
                State = ScanState.Cancelled
            })
        };
        check(!Analysis.Assess(current, new(baseline, DateTimeOffset.UtcNow)).Findings.Any(f => f.Kind is FindingKind.SuspectedBackflow or FindingKind.OriginalRecreated), "cancelled coverage cannot infer historical backflow/recreation");
        check(Analysis.Compare(current).All(x => x.Kind == DifferenceKind.Unverifiable),
            "cancelled coverage cannot produce a certain file comparison");
        var duplicate = current with
        {
            Original = new(a, [file, file with { RelativePath = "ITEM.txt" }], complete)
        };
        try
        {
            check(Analysis.Compare(duplicate).All(x => x.Kind == DifferenceKind.Unverifiable), "case-colliding paths are conservative, not merged or crashed");
        }
        catch (ArgumentException) { check(false, "case-colliding paths are conservative, not merged or crashed"); }
        var valid = current with { Original = new(a, [file], complete) };
        var updated = new DirectorySnapshot(a, [file with { Length = 3 }, file with { RelativePath = "extra" }], new(ScanState.Complete, 2, 4, 4, []));
        check(Analysis.Changes(valid.Original, updated) == (1, 0, 1, 3L) && Analysis.Changes(updated, valid.Original) == (0, 1, 1, -3L), "file and byte deltas in both directions");
        check(Analysis.Changes(current.Original, updated) is null && Analysis.Changes(valid.Target, updated) is null
            && Analysis.Changes(duplicate.Original, updated) is null, "reject incomplete, replaced and ambiguous observations");
        var unbound = new ContentCheck(file.RelativePath, DifferenceKind.HashEqual, DateTimeOffset.UtcNow);
        check(Analysis.Compare(valid, [unbound]).Single().Kind == DifferenceKind.Unverifiable, "unbound digest cannot prove equality");
        string state = Path.Combine(root, "identity-regression");
        var store = new StateStore(state);
        var mismatched = new HistoryEntry(record with
        {
            Id = Guid.NewGuid()
        }, baseline, Analysis.Assess(baseline, null));
        File.WriteAllText(Path.Combine(state, $"scan-{record.Id:N}-{baseline.Id:N}.json"), JsonSerializer.Serialize(mismatched, StateStore.JsonOptions));
        try
        {
            store.LoadHistory(record.Id);
            check(false, "history record and snapshot identities must agree");
        }
        catch (InvalidDataException) { check(true, "history record and snapshot identities must agree"); }
    }
}
