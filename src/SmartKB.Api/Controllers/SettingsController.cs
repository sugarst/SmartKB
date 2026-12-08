using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartKB.Application.Services;
using SmartKB.Application.Dtos;
using SmartKB.AI.Configuration;
using SmartKB.AI.Chat;
using SmartKB.AI.Embedding;
using Microsoft.Extensions.AI;

namespace SmartKB.Api.Controllers;

/// <summary>
/// 运行时配置中心（仅管理员）：系统提示词、检索/重排/生成参数。
/// 保存后立即对新问答生效，无需重启、无需改代码重新发版。
/// 连接串与 ApiKey 不在此处——只允许环境变量注入。
/// </summary>
[ApiController]
[Authorize]
[Route("api/settings")]
public class SettingsController(ISettingsService settings, EmbeddingRebuildService rebuild,
    IHttpClientFactory clients, LlmOptions baseline) : ControllerBase
{
    private bool IsNotAdmin => !User.IsAdmin();

    /// <summary>配置项列表（含默认值、当前生效值、来源）</summary>
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
        => IsNotAdmin ? Forbid() : Ok(await settings.GetAllAsync(ct));

    /// <summary>批量保存；key 白名单 + 类型/范围校验在 SettingsService 内强制</summary>
    [HttpPut]
    public async Task<IActionResult> Update(
        [FromBody] Dictionary<string, JsonElement> updates, CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        var effective = await settings.UpdateAsync(updates, ct);
        return Ok(new { effective, message = "配置已保存；嵌入模型如需重建，请在模型页执行重建并应用" });
    }

    /// <summary>恢复默认（删除所有 rag.* 覆盖记录）</summary>
    [HttpPost("reset")]
    public async Task<IActionResult> Reset(CancellationToken ct)
        => IsNotAdmin ? Forbid() : Ok(await settings.ResetAsync(ct));

    [HttpPost("models/rebuild")]
    public async Task<IActionResult> Rebuild(CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        await rebuild.QueueAsync(ct);
        return Accepted(new { message = "重建已排队；完成前继续使用原嵌入模型" });
    }

    [HttpPost("models/cancel")]
    public async Task<IActionResult> Cancel(CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        await rebuild.CancelAsync(ct);
        return Ok(new { message = "已放弃待应用的嵌入配置" });
    }

    [HttpPost("models/test")]
    public async Task<IActionResult> Test(ModelTestRequest request, CancellationToken ct)
    {
        if (IsNotAdmin) return Forbid();
        if (request.Kind is not ("chat" or "embedding"))
            return BadRequest(new { message = "模型类型须为 chat 或 embedding" });
        var prefix = $"llm.{request.Kind}.";
        var values = new Dictionary<string, JsonElement>
        {
            [prefix + "mode"] = JsonSerializer.SerializeToElement(request.Mode),
            [prefix + "base_url"] = JsonSerializer.SerializeToElement(request.BaseUrl),
            [prefix + "model"] = JsonSerializer.SerializeToElement(request.Model)
        };
        if (request.Kind == "embedding") values[prefix + "dims"] = JsonSerializer.SerializeToElement(request.Dimensions);
        foreach (var (key, value) in values) SettingsService.ValidateModelValue(key, value);
        var options = LlmDefaults.Merge(baseline, LlmDefaults.Apply(LlmDefaults.FromOptions(baseline), values));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            if (request.Kind == "embedding")
            {
                var provider = new OpenAiEmbeddingProvider(clients, options);
                await provider.EmbedBatchAsync(["SmartKB 模型连接测试"], timeout.Token);
            }
            else
            {
                using var client = ChatClientFactory.Create(options);
                await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Reply OK")],
                    new ChatOptions { MaxOutputTokens = 8 }, timeout.Token);
            }
            return Ok(new { success = true, message = request.Kind == "embedding" ? "向量化测试成功，返回 1024 维向量" : "对话测试成功" });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return Ok(new { success = false, message = "测试失败，请检查服务地址、模型、密钥及输出维度；配置未保存" });
        }
    }
}
