using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application.DevProbe;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Moko.Publishing.Xiaohongshu;

namespace Moko.Probe;

internal static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new(MokoJson.Options) { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args).ConfigureAwait(false);
        }
        catch (DevProbeException error)
        {
            Console.Error.WriteLine($"[错误] ({error.Code}) {error.Message}");
            if (!string.IsNullOrWhiteSpace(error.Hint)) Console.Error.WriteLine($"建议：{error.Hint}");
            return 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"[错误] {error.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
        {
            PrintHelp();
            return args.Length == 0 ? 2 : 0;
        }

        var options = ParseOptions(args);
        var command = options.Positionals.Count > 0 ? options.Positionals[0] : "";
        var restArgs = options.Positionals.Count > 1 ? options.Positionals.Skip(1).ToList() : [];

        var socketPath = options.Get("socket") ?? DevProbeProtocol.DefaultSocketPath();
        var asJson = options.Flag("json");
        var timeout = TimeSpan.FromSeconds(ParseDouble(options.Get("timeout"), 45));

        switch (command)
        {
            case "replay":
                return RunReplay(restArgs, options, asJson);

            case "doctor":
            case "tabs":
            case "ax":
            case "probe":
            case "hit":
            case "health":
            case "capture":
                break;

            default:
                Console.Error.WriteLine($"未知命令：{command}");
                PrintHelp();
                return 2;
        }

        JsonObject parameters;
        try
        {
            parameters = BuildOnlineParams(command, restArgs, options);
        }
        catch (DevProbeException error)
        {
            Console.Error.WriteLine($"[参数错误] {error.Message}");
            if (!string.IsNullOrWhiteSpace(error.Hint)) Console.Error.WriteLine($"建议：{error.Hint}");
            return 2;
        }

        var response = await DevProbeClient.SendAsync(socketPath, command, parameters, timeout).ConfigureAwait(false);
        var ok = response["ok"]?.GetValue<bool>() == true;
        if (!ok)
        {
            if (asJson)
            {
                Console.WriteLine(response.ToJsonString(PrettyJson));
                return 1;
            }
            var err = response["error"] as JsonObject;
            Console.Error.WriteLine($"[失败] ({err?["code"]?.GetValue<string>() ?? "unknown"}) {err?["message"]?.GetValue<string>()}");
            if (err?["hint"]?.GetValue<string>() is { Length: > 0 } hint) Console.Error.WriteLine($"建议：{hint}");
            return 1;
        }

        var resultNode = response["result"] ?? new JsonObject();
        if (asJson)
        {
            Console.WriteLine(resultNode.ToJsonString(PrettyJson));
            return 0;
        }

        if (command == "capture")
            return WriteCaptureResult(resultNode as JsonObject ?? new JsonObject(), options);

        PrintHumanReadable(command, resultNode, options);
        return 0;
    }

    private static JsonObject BuildOnlineParams(string command, List<string> positionals, CliOptions options)
    {
        var p = new JsonObject();
        switch (command)
        {
            case "doctor":
            case "tabs":
                return p;

            case "hit":
                {
                    p["target"] = options.Get("target") ?? throw new DevProbeException("missing_target", "hit 需要 --target <key 或 key#index>。");
                    if (double.TryParse(options.Get("x"), out var hx)) p["x"] = hx;
                    if (double.TryParse(options.Get("y"), out var hy)) p["y"] = hy;
                    SetULongIfPresent(p, "tab_id", options.Get("tab"));
                    if (options.Get("file") is { } hitFile)
                    {
                        if (!File.Exists(hitFile)) throw new DevProbeException("file_not_found", $"selector 文件不存在：{hitFile}");
                        p["selectors"] = JsonNode.Parse(File.ReadAllText(hitFile));
                    }
                    else if (options.CssList.Count > 0)
                    {
                        JsonArray sels = [];
                        for (var i = 0; i < options.CssList.Count; i++)
                        {
                            var k = i < options.KeyList.Count && options.KeyList[i] is { Length: > 0 } kk ? options.KeyList[i]! : $"k{i}";
                            sels.Add(new JsonObject { ["key"] = k, ["selector"] = options.CssList[i] });
                        }
                        p["selectors"] = sels;
                    }
                    return p;
                }

            case "ax":
                SetULongIfPresent(p, "tab_id", options.Get("tab"));
                if (options.Get("filter") is { } filter) p["filter"] = filter;
                if (options.Get("limit") is { } limit) p["limit"] = ParseInt(limit, "--limit");
                if (options.Get("max-nodes") is { } maxNodes) p["max_nodes"] = ParseInt(maxNodes, "--max-nodes");
                if (options.Get("max-depth") is { } maxDepth) p["max_depth"] = ParseInt(maxDepth, "--max-depth");
                if (options.Get("scope") is { } scope) p["scope_ref"] = scope;
                if (options.Flag("all")) p["all"] = true;
                return p;

            case "probe":
                {
                    JsonArray selectors = [];
                    if (options.Get("file") is { } filePath)
                    {
                        if (!File.Exists(filePath)) throw new DevProbeException("file_not_found", $"selector 文件不存在：{filePath}");
                        var parsed = JsonNode.Parse(File.ReadAllText(filePath));
                        selectors = parsed as JsonArray ?? throw new DevProbeException("invalid_file", "selector 文件必须是 JSON 数组（CSS 字符串数组或含 key/selector 的对象数组）。");
                    }
                    for (var i = 0; i < options.CssList.Count; i++)
                    {
                        var css = options.CssList[i];
                        if (i < options.KeyList.Count && options.KeyList[i] is { Length: > 0 } key)
                            selectors.Add(new JsonObject { ["key"] = key, ["selector"] = css });
                        else
                            selectors.Add(css);
                    }
                    if (selectors.Count == 0)
                        throw new DevProbeException("missing_selectors", "probe 需要至少一个 --css <selector> 或 --file <selectors.json>。", "示例：moko-probe probe --css '.d-input input' --key title");
                    p["selectors"] = selectors;
                    SetULongIfPresent(p, "tab_id", options.Get("tab"));
                    if (options.Get("platform") is { } platform) p["platform"] = platform;
                    return p;
                }

            case "health":
                {
                    if (options.Get("platform") is { } platform) p["platform"] = platform;
                    SetULongIfPresent(p, "tab_id", options.Get("tab"));
                    if (options.Flag("fresh")) p["fresh"] = true;
                    return p;
                }

            case "capture":
                {
                    var scenario = options.Get("scenario") ?? (positionals.Count > 0 ? positionals[0] : null);
                    if (string.IsNullOrWhiteSpace(scenario))
                        throw new DevProbeException("missing_scenario", "capture 需要 --scenario <场景名>（如 editor_empty、login_required）。");
                    p["scenario"] = scenario;
                    if (options.Get("platform") is { } platform) p["platform"] = platform;
                    if (options.Get("note") is { } note) p["note"] = note;
                    SetULongIfPresent(p, "tab_id", options.Get("tab"));
                    return p;
                }

            default:
                return p;
        }
    }

    private static int WriteCaptureResult(JsonObject result, CliOptions options)
    {
        if (result["sample"] is not { } sampleNode)
        {
            Console.Error.WriteLine("[失败] 服务端未返回样本内容");
            return 1;
        }
        var outPath = options.Get("out") ?? result["suggested_relative_path"]?.GetValue<string>() ?? "capture.json";
        var fullPath = Path.GetFullPath(outPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(fullPath, sampleNode.ToJsonString(PrettyJson) + Environment.NewLine);

        Console.WriteLine($"[已保存] {fullPath}");
        Console.WriteLine($"平台={result["platform"]?.GetValue<string>()}  页面阶段={result["page_state"]?.GetValue<string>()}  环境={result["environment"]?.GetValue<string>()}  元素数={result["element_count"]?.GetValue<int>()}");
        Console.WriteLine("提示：expected 字段记录的是当前感知规则的判定快照；若本次采样发现规则本身误判，请修正样本 expected 或调整 Profile 后再入库。");
        Console.WriteLine($"离线回放验证：moko-probe replay {outPath}");
        return 0;
    }

    private static int RunReplay(List<string> targets, CliOptions options, bool asJson)
    {
        if (targets.Count == 0)
        {
            Console.Error.WriteLine("replay 需要指定样本 JSON 文件或包含样本的目录。示例：moko-probe replay fixtures/captures");
            return 2;
        }

        var files = new List<string>();
        foreach (var target in targets)
        {
            if (Directory.Exists(target))
                files.AddRange(Directory.EnumerateFiles(target, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal));
            else if (File.Exists(target))
                files.Add(target);
            else
            {
                Console.Error.WriteLine($"样本路径不存在：{target}");
                return 2;
            }
        }

        files = files.Distinct(StringComparer.Ordinal).ToList();
        var registry = CreateRegistry();
        var platformFilter = options.Get("platform");
        var samples = new List<(string Path, PlatformScenarioSample Sample)>();
        foreach (var file in files)
        {
            PlatformScenarioSample sample;
            try
            {
                sample = PlatformScenarioSample.Parse(File.ReadAllText(file));
            }
            catch (Exception)
            {
                continue; // 跳过目录中不是场景样本的普通 json
            }
            if (!string.IsNullOrWhiteSpace(platformFilter) && !string.Equals(sample.Platform, platformFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            samples.Add((file, sample));
        }

        if (samples.Count == 0)
        {
            Console.Error.WriteLine("未找到匹配的场景样本文件（*.json 且含 schema_version/observation 字段）。");
            return 2;
        }

        var results = new List<(string Path, ScenarioReplayReport Report)>();
        foreach (var (path, sample) in samples)
            results.Add((path, PlatformScenarioReplay.Run(registry, sample)));

        var allOk = results.All(r => r.Report.Ok);
        if (asJson)
        {
            var arr = new JsonArray();
            foreach (var (path, report) in results)
            {
                arr.Add(new JsonObject
                {
                    ["file"] = path,
                    ["platform"] = report.Platform,
                    ["scenario"] = report.Scenario,
                    ["ok"] = report.Ok,
                    ["checks"] = new JsonArray(report.Checks.Select(c => (JsonNode)new JsonObject
                    {
                        ["name"] = c.Name,
                        ["ok"] = c.Ok,
                        ["expected"] = c.Expected,
                        ["actual"] = c.Actual,
                        ["detail"] = c.Detail,
                    }).ToArray()),
                    ["warnings"] = new JsonArray(report.Warnings.Select(w => (JsonNode)w).ToArray()),
                    ["adapter_decision"] = report.AdapterDecision?.DeepClone(),
                });
            }
            Console.WriteLine(arr.ToJsonString(PrettyJson));
        }
        else
        {
            foreach (var (path, report) in results)
            {
                Console.WriteLine($"{(report.Ok ? "[PASS]" : "[FAIL]")} {report.Platform}/{report.Scenario}  ({path})");
                foreach (var check in report.Checks)
                {
                    if (check.Ok && !options.Flag("verbose")) continue;
                    var prefix = check.Ok ? "  ✓" : "  ✗";
                    Console.WriteLine($"{prefix} {check.Name}: 期望={check.Expected ?? "-"} 实际={check.Actual ?? "-"} — {check.Detail}");
                }
                if (report.AdapterDecision is { } ad)
                {
                    Console.WriteLine($"  · Adapter 首步推演：decision={ad["decision_type"]} next_step={ad["step"]} action={ad["action_kind"]?.GetValue<string>() ?? "-"}");
                }
                foreach (var warning in report.Warnings)
                    Console.WriteLine($"  ! {warning}");
            }
            Console.WriteLine($"合计 {results.Count} 份样本：{(allOk ? "全部通过" : $"失败 {results.Count(r => !r.Report.Ok)} 份")}");
        }

        return allOk ? 0 : 1;
    }

    private static void PrintHumanReadable(string command, JsonNode resultNode, CliOptions options)
    {
        var obj = resultNode as JsonObject;
        switch (command)
        {
            case "hit" when obj is not null:
                Console.WriteLine(obj.ToJsonString());
                break;
            case "doctor" when obj is not null:
                Console.WriteLine($"{(obj["overall_ok"]?.GetValue<bool>() == true ? "[整体就绪]" : "[存在问题]")} CDP 会话开关={(obj["cdp_enabled"]?.GetValue<bool>() == true ? "开" : "关")}");
                foreach (var item in (obj["checks"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var status = item["status"]?.GetValue<string>() ?? "";
                    Console.WriteLine($"  [{status.ToUpperInvariant()}] {item["name"]}：{item["detail"]}");
                    if (item["hint"]?.GetValue<string>() is { Length: > 0 } hint) Console.WriteLine($"        → {hint}");
                }
                break;

            case "tabs" when obj is not null:
                foreach (var item in (obj["tabs"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var activeMark = item["active"]?.GetValue<bool>() == true ? "*" : " ";
                    var platform = item["platform_id"]?.GetValue<string>() ?? "-";
                    var fixture = item["is_local_fixture"]?.GetValue<bool>() == true ? "(fixture)" : "";
                    var observable = item["observable_by_content_script"]?.GetValue<bool>() == true ? "可观察" : (item["restricted"]?.GetValue<bool>() == true ? "受限页" : "不在注入域名");
                    Console.WriteLine($"{activeMark} tab_id={item["tab_id"]}  [{platform}{fixture} | {observable}]  {item["title"]}");
                    Console.WriteLine($"     {item["url"]}");
                }
                break;

            case "ax" when obj is not null:
                Console.WriteLine($"AX 快照 snapshot_id={obj["snapshot_id"]?.GetValue<string>()}  命中 {obj["matched_count"]} 项，显示 {obj["returned_count"]} 项，truncated={obj["truncated"]}");
                foreach (var item in (obj["items"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var r = item["ref"]?.GetValue<string>() ?? "     ";
                    var role = item["role"]?.GetValue<string>() ?? "";
                    var name = item["name"]?.GetValue<string>() ?? item["value"]?.GetValue<string>() ?? "";
                    var indent = new string(' ', Math.Min(24, (item["depth"]?.GetValue<int>() ?? 0) * 2));
                    Console.WriteLine($"{indent}{r,-6} {role,-14} {Truncate(name, 70)}");
                }
                break;

            case "probe" when obj is not null:
                Console.WriteLine($"页面：{obj["url"]}  平台：{obj["platform_id"]?.GetValue<string>() ?? "未识别"}");
                foreach (var item in (obj["results"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var overlap = item["protected_overlap"]?.GetValue<bool>() == true ? "  [⚠ 命中保护提交 selector]" : "";
                    Console.WriteLine($"  {item["key"]}  匹配={item["match_count"]} 安全={item["safe_count"]} 可见={item["visible_count"]} 可用={item["enabled_count"]} 唯一可见={item["unique_visible"]}{overlap}");
                    Console.WriteLine($"    selector: {item["selector"]}");
                    foreach (var s in (item["samples"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var text = s["value"]?.GetValue<string>() ?? s["text"]?.GetValue<string>() ?? "";
                        Console.WriteLine($"      · role={s["role"]} visible={s["visible"]} enabled={s["enabled"]} text={Truncate(text, 80)}");
                    }
                }
                break;

            case "health" when obj is not null:
                Console.WriteLine($"平台={obj["platform"]?.GetValue<string>() ?? "-"}  页面阶段={obj["page_state"]?["id"]}  编辑器就绪={obj["page_state"]?["is_editor_ready"]}  账号={obj["account"]?["display_name"] ?? obj["account_read_status"]}");
                if (obj["selectors"] is JsonObject sel)
                    Console.WriteLine($"Selector 体检：status={sel["status"]}  问题项={string.Join(", ", (sel["problem_selectors"] as JsonArray ?? []).Select(n => n?.GetValue<string>()))}");
                foreach (var f in (obj["features"] as JsonArray ?? []).OfType<JsonObject>())
                    Console.WriteLine($"  [{f["availability"]}] {f["id"]} ({f["reason_code"]})");
                break;

            default:
                Console.WriteLine(resultNode.ToJsonString(PrettyJson));
                break;
        }
    }

    private static PlatformRegistry CreateRegistry() =>
        new([new XiaohongshuAdapter(), new TwitterAdapter(), new LocalFixtureAdapter()]);

    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            moko-probe — Moko 开发期平台感知与回放 CLI（Issue #44）

            用法：moko-probe [--socket <path>] [--json] <command> [options]

            在线命令（连接桌面 Debug 进程内的开发探针桥 dev-probe.sock，不影响 native.sock）：
              doctor                                  扩展连接、build 版本、CDP 开关、浏览器门与 content script 注入自检
              tabs                                    列出标签页、平台/fixture 识别与 content script 匹配状态（无需 CDP）
              ax [--tab ID] [--filter 文本] [--limit N] [--all] [--max-nodes N] [--scope @eX]
                                                      AX 无障碍树快照（需会话 CDP 开关开启），输出嵌套展开的 @e ref 列表
              probe (--css <css> [--key <名>])... [--tab ID] [--platform ID]
                    或 probe --file <selectors.json>   只读试算候选 CSS（命中/可见/可用/唯一/保护目标重叠），无需 CDP
              hit --target <key#index> --x <px> --y <px> [--file <selectors.json>]
                                                      只读回读 hit_test（elementFromPoint 包含判定）真实结果，不移动鼠标不写 DOM
              health [--platform ID] [--tab ID] [--fresh]
                                                      调用共享 L1 感知服务输出功能可用性与 selector 体检摘要
              capture --scenario <名称> [--platform ID] [--tab ID] [--out 路径] [--note 说明]
                                                      按平台全量 selector 只读采样真实页面，脱敏后写场景样本 JSON

            离线命令（不依赖桌面端或浏览器在线）：
              replay <样本.json|目录>... [--platform ID] [--verbose] [--json]
                                                      批量回放平台识别、页面阶段、功能可用性、selector 健康与 Adapter 状态机冒烟
        """);
    }

    private static void SetULongIfPresent(JsonObject target, string key, string? raw)
    {
        if (raw is null) return;
        if (!ulong.TryParse(raw, out var value)) throw new DevProbeException("invalid_params", $"{key} 必须是非负整数：{raw}");
        target[key] = value;
    }

    private static int ParseInt(string raw, string name) =>
        int.TryParse(raw, out var value) ? value : throw new DevProbeException("invalid_params", $"{name} 必须是整数：{raw}");

    private static double ParseDouble(string? raw, double fallback) =>
        double.TryParse(raw, out var value) && value > 0 ? value : fallback;

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    private sealed class CliOptions
    {
        public Dictionary<string, string?> Values { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
        public List<string> CssList { get; } = [];
        public List<string?> KeyList { get; } = [];
        public List<string> Positionals { get; } = [];

        public string? Get(string name) => Values.TryGetValue(name, out var value) ? value : null;
        public bool Flag(string name) => Flags.Contains(name);
    }

    private static CliOptions ParseOptions(string[] args)
    {
        var result = new CliOptions();
        var valueFlags = new HashSet<string>(StringComparer.Ordinal)
        {
            "socket", "timeout", "tab", "filter", "limit", "max-nodes", "max-depth", "scope",
            "file", "platform", "out", "note", "scenario", "target", "x", "y",
        };
        var plainFlags = new HashSet<string>(StringComparer.Ordinal) { "json", "all", "fresh", "verbose" };

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--css")
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--css 需要一个参数");
                result.CssList.Add(args[++i]);
                result.KeyList.Add(null);
                continue;
            }
            if (token == "--key")
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--key 需要一个参数");
                if (result.CssList.Count == 0) throw new ArgumentException("--key 必须跟在对应的 --css 之后");
                result.KeyList[^1] = args[++i];
                continue;
            }
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var name = token[2..];
                if (valueFlags.Contains(name))
                {
                    if (i + 1 >= args.Length) throw new ArgumentException($"--{name} 需要一个参数");
                    result.Values[name] = args[++i];
                }
                else if (plainFlags.Contains(name))
                {
                    result.Flags.Add(name);
                }
                else
                {
                    throw new ArgumentException($"未知选项：{token}");
                }
                continue;
            }
            result.Positionals.Add(token);
        }
        return result;
    }
}
