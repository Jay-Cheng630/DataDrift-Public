using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDrift.Core;

public static class Reports
{
    public static string Json(HistoryEntry entry, string? hiddenPrefix = null)
    {
        var report = new
        {
            Product = "DataDrift",
            Version = ProductInfo.Version,
            Safety = "仅观察，不删除、迁移或修复。逻辑大小不是实际磁盘占用，也不是可释放空间。元数据一致不等于内容一致。首次观察不是实际发生时间。",
            Unverified = new[] { "写入进程和异常实际发生原因未知", "活动文件的时间一致性无法保证", "实际分配空间未测量", "历史备份未自动分析" },
            Entry = entry,
            Differences = Analysis.Compare(entry.Snapshot, entry.ContentChecks)
        };
        return RedactedJson(report, hiddenPrefix);
    }

    public static string RedactedJson<T>(T report, string? hiddenPrefix)
    {
        var node = JsonSerializer.SerializeToNode(report, StateStore.JsonOptions)!;
        var prefixes = (hiddenPrefix ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(p => p.Length).ToArray();
        string Hide(string value)
        {
            foreach (string prefix in prefixes)
                value = value.Replace(prefix, "[隐藏前缀]", StringComparison.OrdinalIgnoreCase);
            return value;
        }
        void Redact(JsonNode? n)
        {
            if (n is JsonObject obj)
                foreach (var key in obj.Select(p => p.Key).ToArray())
                    if (obj[key] is JsonValue v && v.TryGetValue<string>(out var text))
                        obj[key] = Hide(text);
                    else
                        Redact(obj[key]);
            else if (n is JsonArray array)
                for (int i = 0; i < array.Count; i++)
                    if (array[i] is JsonValue v && v.TryGetValue<string>(out var text))
                        array[i] = Hide(text);
                    else
                        Redact(array[i]);
        }
        if (!string.IsNullOrWhiteSpace(hiddenPrefix))
            Redact(node);
        return node.ToJsonString(StateStore.JsonOptions);
    }
    public static string Html(HistoryEntry entry, string? hiddenPrefix = null)
    {
        string json = Json(entry, hiddenPrefix);
        var root = JsonNode.Parse(json)!;
        string E(JsonNode? node) => WebUtility.HtmlEncode(node?.ToString() ?? "未知");
        string Label<T>(JsonNode? value, Func<T, string> translate) where T : struct, Enum =>
            Enum.TryParse<T>(value?.ToString(), out var parsed) ? WebUtility.HtmlEncode(translate(parsed)) : "未知";
        var item = root["Entry"]!;
        var scan = item["Snapshot"]!;
        var output = new System.Text.StringBuilder("""
            <!doctype html>
            <html lang="zh-CN">
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <title>DataDrift 扫描报告</title>
            <style>
            :root { color-scheme:light dark; --ink:#191a20; --paper:white; --line:#e5e6eb; --tone:#f7f8fa; --accent:#2359db }
            @media screen and (prefers-color-scheme:dark) {
              :root { --ink:#f3f3f5; --paper:#191a1e; --line:#35363c; --tone:#222327; --accent:#98b8ff }
            }
            body { font:15px/1.65 system-ui; max-width:1024px; margin:32px auto; padding:0 24px;
                   color:var(--ink); background:var(--paper); overflow-wrap:anywhere }
            h1 { font-size:26px } h2 { font-size:18px; margin-top:32px }
            table { width:100%; border-collapse:collapse; font-variant-numeric:tabular-nums }
            th { background:var(--tone) }
            td, th { text-align:left; border-bottom:1px solid var(--line); padding:10px }
            pre { white-space:pre-wrap }
            article { border-left:3px solid var(--accent); padding-left:16px; margin:20px 0 }
            summary { cursor:pointer; color:var(--accent) }
            </style>
            <h1>DataDrift 扫描报告</h1>
            """);
        output.Append($"<p>版本 {E(root["Version"])}　观察完成 {E(scan["Finished"])}</p><h2>{E(item["Record"]?["Name"])}</h2>");
        output.Append("<table><tr><th>端点</th><th>路径</th><th>覆盖状态</th><th>文件数</th><th>逻辑字节</th></tr>");
        foreach (string side in new[] { "Original", "Target" })
        {
            var d = scan[side]!;
            output.Append($"<tr><td>{(side == "Original" ? "原目录" : "预期目标")}</td><td>{E(d["Endpoint"]?["Path"])}</td><td>{Label<ScanState>(d["Coverage"]?["State"], UserText.State)}</td><td>{E(d["Coverage"]?["Files"])}</td><td>{E(d["Coverage"]?["LogicalBytes"])}</td></tr>");
        }
        output.Append("</table><h2>扫描覆盖与限制</h2><ul>");
        foreach (string side in new[] { "Original", "Target" })
        {
            string name = side == "Original" ? "原目录" : "预期目标";
            foreach (var limitation in scan[side]?["Coverage"]?["Limitations"]?.AsArray() ?? [])
                output.Append($"<li>{name}：{E(limitation)}</li>");
        }
        output.Append("</ul><h2>发现与依据</h2>");
        foreach (var finding in item["Assessment"]!["Findings"]!.AsArray())
        {
            output.Append($"<article><strong>{Label<FindingKind>(finding?["Kind"], UserText.Finding)}</strong><p>{E(finding?["Evidence"]?["Basis"])}</p><p>基线：{E(finding?["Evidence"]?["Baseline"])}</p><p>当前：{E(finding?["Evidence"]?["Current"])}</p><p>首次观察：{E(finding?["FirstObservedAt"] ?? finding?["ObservedAt"])}</p><p>人工核实：{E(finding?["ManualCheck"])}</p></article>");
        }
        var differences = root["Differences"]!.AsArray();
        output.Append($"<h2>文件比较</h2><p>共 {differences.Count} 项，表格显示前 2,000 项；元数据一致不代表内容一致。按需内容校验时间见完整证据。</p><table><tr><th>相对路径</th><th>比较结果</th></tr>");
        foreach (var d in differences.Take(2000))
            output.Append($"<tr><td>{E(d?["RelativePath"])}</td><td>{Label<DifferenceKind>(d?["Kind"], UserText.Difference)}</td></tr>");
        output.Append("</table><h2>按需内容校验</h2><p>结果反映校验时的文件内容。</p><ul>");
        foreach (var check in item["ContentChecks"]?.AsArray() ?? [])
            output.Append($"<li>{E(check?["RelativePath"])}：{Label<DifferenceKind>(check?["Result"], UserText.Difference)}，校验于 {E(check?["ObservedAt"])}</li>");
        output.Append($"</ul><h2>安全边界与未核验事项</h2><p>{E(root["Safety"])}</p><ul>");
        foreach (var limitation in root["Unverified"]!.AsArray())
            output.Append($"<li>{E(limitation)}</li>");
        output.Append($"</ul><details><summary>完整机器可读证据（含覆盖限制、身份和哈希时间）</summary><pre>{WebUtility.HtmlEncode(json)}</pre></details></html>");
        return output.ToString();
    }
}
