using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartKB.AI.Configuration;

/// <summary>
/// 模型模式只有两种：Local（本地 OpenAI 兼容服务，如 Ollama / Foundry Local）
/// 与 Online（在线 OpenAI 兼容接口，如智谱 / Agnes）。
/// Chat 与 Embedding 各自持有 Mode，允许「在线聊天 + 本地嵌入」等任意组合。
/// </summary>
public static class LlmModes
{
    public const string Local = "Local";
    public const string Online = "Online";

    public static readonly string[] All = [Local, Online];

    public static bool IsValid(string? mode) =>
        mode is not null && All.Contains(mode, StringComparer.OrdinalIgnoreCase);

    public static bool IsLocal(string? mode) =>
        string.Equals(mode, Local, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? mode, string fallback) =>
        IsValid(mode) ? mode! : fallback;
}

/// <summary>
/// OpenAI 兼容端点的 BaseUrl 归一：已是版本路径（/v1、/v4 等）保持原样，
/// 裸地址（Ollama 常见写法 http://localhost:11434）补 /v1，最后统一以 / 结尾。
/// </summary>
public static class OpenAiEndpoint
{
    public static string Normalize(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        var last = new Uri(trimmed).AbsolutePath.Trim('/').Split('/').LastOrDefault() ?? "";
        var isVersion = last.Length >= 2 &&
            char.ToLowerInvariant(last[0]) == 'v' && last.Skip(1).All(char.IsDigit);
        return isVersion ? trimmed + "/" : trimmed + "/v1/";
    }
}

/// <summary>
/// LLM 部署配置（与 appsettings Llm 节对应）。
/// Chat / Embedding 两块结构对称，各自独立选择本地或在线；ApiKey 仅环境变量注入。
/// </summary>
public class LlmOptions
{
    public ChatLlmOptions Chat { get; set; } = new();
    public EmbeddingLlmOptions Embedding { get; set; } = new();
}

/// <summary>对话模型配置：Mode=Local 走本地兼容端点，Mode=Online 走在线兼容端点（需 ApiKey）。</summary>
public class ChatLlmOptions
{
    public string Mode { get; set; } = LlmModes.Online;
    public string BaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";
    public string ChatModel { get; set; } = "glm-4.7";
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>
/// 嵌入模型配置：与 Chat 完全对称的 Local / Online 二选一。
/// EmbeddingDims 必须等于向量库列维度（vector(1024)），换模型需重建索引。
/// </summary>
public class EmbeddingLlmOptions
{
    public string Mode { get; set; } = LlmModes.Local;
    public string BaseUrl { get; set; } = "http://localhost:11434/v1";
    public string EmbeddingModel { get; set; } = "bge-m3";
    public int EmbeddingDims { get; set; } = 1024;
    public string ApiKey { get; set; } = "ollama";
}

/// <summary>
/// LLM 运行时配置（后台可改的部分）。
/// 只有 Chat 三项可运行时覆盖；Embedding 字段是部署配置的只读快照，
/// 不参与 sys_settings 覆盖——换 Embedding 等于换向量空间，必须走受控重建。
/// ApiKey 永远只走环境变量，不进配置中心。
/// </summary>
public record LlmRuntimeSettings
{
    /// <summary>Local / Online；空字符串 = 未覆盖</summary>
    public string ChatMode { get; init; } = "";
    public string ChatBaseUrl { get; init; } = "";
    public string ChatModel { get; init; } = "";

    /// <summary>Embedding 只读快照（来自部署配置，供后台展示当前生效值）</summary>
    public string EmbeddingMode { get; init; } = "";
    public string EmbeddingBaseUrl { get; init; } = "";
    public string EmbeddingModel { get; init; } = "";
    public int EmbeddingDims { get; init; }

    /// <summary>配置版本号（缓存失效与后台展示）</summary>
    [JsonIgnore]
    public int Version { get; init; }

    public static readonly LlmRuntimeSettings Empty = new();

    public bool IsEmpty =>
        ChatMode.Length == 0 && ChatBaseUrl.Length == 0 && ChatModel.Length == 0;
}

/// <summary>模型配置项元数据与合并逻辑（后台可编辑项、默认值、sys_settings 覆盖应用）</summary>
public static class LlmDefaults
{
    public static readonly string[] AllowedModes = LlmModes.All;

    /// <summary>后台可编辑的配置项元数据（前端据此渲染表单）；Embedding 不在此列</summary>
    public static readonly IReadOnlyList<RagSettingDescriptor> Descriptors =
    [
        new("llm.chat.mode", "对话模式", "llm", "enum",
            "Local=本地服务（Ollama / Foundry Local），Online=在线 OpenAI 兼容接口；Embedding 不随此切换"),
        new("llm.chat.base_url", "对话端点", "llm", "string",
            "OpenAI 兼容 BaseUrl，如 https://open.bigmodel.cn/api/paas/v4；留空沿用部署配置"),
        new("llm.chat.model", "对话模型", "llm", "string",
            "如 glm-4.7；留空沿用部署配置")
    ];

    /// <summary>静态配置作为默认基线（部署时的 appsettings / 环境变量）</summary>
    public static LlmRuntimeSettings FromOptions(LlmOptions o) => new()
    {
        ChatMode = o.Chat.Mode,
        ChatBaseUrl = o.Chat.BaseUrl,
        ChatModel = o.Chat.ChatModel,
        EmbeddingMode = o.Embedding.Mode,
        EmbeddingBaseUrl = o.Embedding.BaseUrl,
        EmbeddingModel = o.Embedding.EmbeddingModel,
        EmbeddingDims = o.Embedding.EmbeddingDims
    };

    /// <summary>把 sys_settings 覆盖项应用到默认配置（纯函数，可单测）。
    /// 非法模式静默回退默认，坏配置不拖垮问答（与 RAG 配置同一原则）。
    /// Embedding 快照始终沿用部署配置，不受覆盖影响。</summary>
    public static LlmRuntimeSettings Apply(LlmRuntimeSettings defaults,
        IReadOnlyDictionary<string, JsonElement> overrides)
    {
        JsonElement? O(string key) => overrides.TryGetValue(key, out var v) ? v : null;
        string? Str(string key) => O(key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

        string Pick(string key, string fallback)
        {
            var s = Str(key);
            return string.IsNullOrWhiteSpace(s) ? fallback : s.Trim();
        }

        var mode = LlmModes.Normalize(Pick("llm.chat.mode", defaults.ChatMode), defaults.ChatMode);

        return defaults with
        {
            ChatMode = mode,
            ChatBaseUrl = Pick("llm.chat.base_url", defaults.ChatBaseUrl),
            ChatModel = Pick("llm.chat.model", defaults.ChatModel),
            // Embedding 快照不可被后台覆盖
            EmbeddingMode = defaults.EmbeddingMode,
            EmbeddingBaseUrl = defaults.EmbeddingBaseUrl,
            EmbeddingModel = defaults.EmbeddingModel,
            EmbeddingDims = defaults.EmbeddingDims
        };
    }

    /// <summary>把运行时设置合并进静态 LlmOptions：仅 Chat 的模式 / 端点 / 模型名可覆盖，
    /// ApiKey 与整个 Embedding 块只来自静态配置（环境变量）。结果交给各客户端工厂。</summary>
    public static LlmOptions Merge(LlmOptions baseline, LlmRuntimeSettings s)
    {
        var chatMode = string.IsNullOrWhiteSpace(s.ChatMode)
            ? baseline.Chat.Mode
            : LlmModes.Normalize(s.ChatMode, baseline.Chat.Mode);

        return new LlmOptions
        {
            Chat = new ChatLlmOptions
            {
                Mode = chatMode,
                BaseUrl = Or(s.ChatBaseUrl, baseline.Chat.BaseUrl),
                ChatModel = Or(s.ChatModel, baseline.Chat.ChatModel),
                ApiKey = baseline.Chat.ApiKey // 密钥绝不进配置中心
            },
            Embedding = new EmbeddingLlmOptions
            {
                Mode = baseline.Embedding.Mode,
                BaseUrl = baseline.Embedding.BaseUrl,
                EmbeddingModel = baseline.Embedding.EmbeddingModel,
                EmbeddingDims = baseline.Embedding.EmbeddingDims,
                ApiKey = baseline.Embedding.ApiKey
            }
        };

        static string Or(string runtime, string fallback) =>
            string.IsNullOrWhiteSpace(runtime) ? fallback : runtime.Trim();
    }

    /// <summary>当前生效的对话模型名（观测记录用）</summary>
    public static string ResolveChatModel(LlmOptions baseline, LlmRuntimeSettings s) =>
        Merge(baseline, s).Chat.ChatModel;
}

/// <summary>
/// 运行时模型配置提供者。定义在 AI 层（依赖倒置），由 Application 层实现（读 sys_settings）。
/// 与 IRagSettingsProvider 同款：实现是 Scoped（依赖 DbContext），单例消费者经 IServiceScopeFactory 解析。
/// </summary>
public interface ILlmSettingsProvider
{
    Task<LlmRuntimeSettings> GetAsync(CancellationToken ct = default);
}

/// <summary>未接配置中心时的静态实现（单测 / 独立运行场景）：全部沿用部署配置</summary>
public class StaticLlmSettingsProvider : ILlmSettingsProvider
{
    public static readonly StaticLlmSettingsProvider Empty = new();

    public Task<LlmRuntimeSettings> GetAsync(CancellationToken ct = default) =>
        Task.FromResult(LlmRuntimeSettings.Empty);
}
