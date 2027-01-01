namespace DataDrift.Core;

public static class UserText
{
    public static string Kind(EndpointKind kind) => kind switch
    {
        EndpointKind.Directory => "普通目录",
        EndpointKind.Junction => "目录联接",
        EndpointKind.SymbolicLink => "符号链接",
        EndpointKind.VolumeMount => "卷挂载点",
        EndpointKind.UnsupportedReparse => "不支持的重解析点",
        EndpointKind.Missing => "路径不存在",
        EndpointKind.AccessDenied => "权限不足",
        _ => "未知"
    };
    public static string State(ScanState state) => state switch { ScanState.Complete => "完整", ScanState.Incomplete => "不完整", ScanState.Cancelled => "已取消", _ => "失败" };
    public static string Difference(DifferenceKind kind) => kind switch
    {
        DifferenceKind.OriginalOnly => "仅原目录观察到",
        DifferenceKind.TargetOnly => "仅目标观察到",
        DifferenceKind.MetadataEqual => "元数据一致，内容未核验",
        DifferenceKind.MetadataDifferent => "元数据不同，内容未核验",
        DifferenceKind.HashEqual => "SHA-256 一致",
        DifferenceKind.HashDifferent => "SHA-256 不同",
        _ => "无法核验"
    };
    public static string Finding(FindingKind kind) => kind switch
    {
        FindingKind.NoBaseline => "未建立基线",
        FindingKind.Normal => "已检查范围内正常",
        FindingKind.LinkTargetChanged => "联接目标不符",
        FindingKind.BrokenLink => "联接目标无法访问",
        FindingKind.OriginalRecreated => "原目录重新建立",
        FindingKind.SuspectedBackflow => "疑似数据回流",
        FindingKind.IndependentGrowth => "已观察到独立数据增长",
        FindingKind.ContentFork => "存在内容分叉证据",
        FindingKind.TargetMissing => "目标目录缺失",
        FindingKind.Incomplete => "扫描不完整",
        FindingKind.AccessDenied => "权限不足",
        _ => "无法判断"
    };
}
