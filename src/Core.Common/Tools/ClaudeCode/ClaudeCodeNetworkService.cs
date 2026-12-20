using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Common.Tools.ClaudeCode;

/// <summary>
/// Claude Code 原生 OAuth 2.0 PKCE 认证 & 第三方 API 中转站探测服务：
/// 1. 实现 Anthropic 官方 Claude Code PKCE 浏览器授权、Authorization Code 换取 Token 与自动落盘 ~/.claude/.credentials.json；
/// 2. 支持中转站 /v1/models 模型列表自动拉取（兼容 OpenAI 与 Anthropic 两种响应格式）；
/// 3. 支持中转站端到端连通性测试（模型目录检测 + 1-token Messages 协议握手验证）。
/// </summary>
public static class ClaudeCodeNetworkService
{
    public const string OfficialOAuthClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    public const string OfficialAuthorizeEndpoint = "https://claude.ai/oauth/authorize";
    public const string OfficialTokenEndpoint = "https://console.anthropic.com/v1/oauth/token";
    public const string OfficialRedirectUri = "https://console.anthropic.com/oauth/code/callback";
    public const string OfficialScopes = "org:create_api_key user:profile user:inference";
    public const string OfficialCliUserAgent = "claude-cli/2.1.76 (external, cli)";

    /// <summary>生成一组标准的 PKCE (S256) Claude 官方 OAuth 授权链接与校验上下文。</summary>
    public static ClaudeOAuthSession CreateOAuthSession()
    {
        var verifierBytes = RandomNumberGenerator.GetBytes(32);
        string codeVerifier = Base64UrlEncode(verifierBytes);
        string codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        string state = Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

        var query = string.Join("&", new[]
        {
            "code=true",
            $"client_id={Uri.EscapeDataString(OfficialOAuthClientId)}",
            "response_type=code",
            $"redirect_uri={Uri.EscapeDataString(OfficialRedirectUri)}",
            $"scope={Uri.EscapeDataString(OfficialScopes)}",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "code_challenge_method=S256",
            $"state={Uri.EscapeDataString(state)}",
        });

        return new ClaudeOAuthSession(
            AuthorizeUrl: $"{OfficialAuthorizeEndpoint}?{query}",
            CodeVerifier: codeVerifier,
            State: state,
            RedirectUri: OfficialRedirectUri,
            CreatedAt: DateTimeOffset.UtcNow);
    }

    /// <summary>解析用户粘贴的 Anthropic 授权回调内容（兼容 code#state、完整回调 URL 或纯 code）。</summary>
    public static (string Code, string? State) ParseAuthorizationCodeInput(string? rawInput, string fallbackState)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return ("", fallbackState);
        var trimmed = rawInput.Trim();

        // 情况 1：用户粘贴了完整回调 URL，如 https://console.anthropic.com/oauth/code/callback?code=xxx&state=yyy
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                string? code = null, state = null;
                var q = uri.Query.TrimStart('?');
                foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = Uri.UnescapeDataString(pair[..eq]);
                    var v = Uri.UnescapeDataString(pair[(eq + 1)..]);
                    if (k.Equals("code", StringComparison.OrdinalIgnoreCase)) code = v;
                    else if (k.Equals("state", StringComparison.OrdinalIgnoreCase)) state = v;
                }
                if (!string.IsNullOrWhiteSpace(code))
                    return (code.Trim(), string.IsNullOrWhiteSpace(state) ? fallbackState : state.Trim());
            }
        }

        // 情况 2：Anthropic 回调页面直接复制的 code#state 格式
        int hashIdx = trimmed.IndexOf('#');
        if (hashIdx > 0)
        {
            var code = trimmed[..hashIdx].Trim();
            var state = trimmed[(hashIdx + 1)..].Trim();
            return (code, string.IsNullOrWhiteSpace(state) ? fallbackState : state);
        }

        return (trimmed, fallbackState);
    }

    /// <summary>使用 PKCE code_verifier 向 Anthropic OAuth 令牌端点换取 Access/Refresh Token 并写入本地凭据。</summary>
    public static async Task<ClaudeOAuthExchangeResult> ExchangeOAuthCodeAsync(
        ClaudeOAuthSession session,
        string rawCodeInput,
        ClaudeCodePluginService pluginService,
        HttpClient httpClient,
        CancellationToken ct = default,
        string? dedicatedProxyAddress = null,
        string? officialManagedProxyUrl = null)
    {
        var (code, state) = ParseAuthorizationCodeInput(rawCodeInput, session.State);
        if (string.IsNullOrWhiteSpace(code))
            return new ClaudeOAuthExchangeResult(false, "请先粘贴 Anthropic 授权页面返回的授权码（code#state）");

        try
        {
            var body = new JsonObject
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["state"] = state ?? session.State,
                ["client_id"] = OfficialOAuthClientId,
                ["redirect_uri"] = session.RedirectUri,
                ["code_verifier"] = session.CodeVerifier,
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, OfficialTokenEndpoint)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("User-Agent", OfficialCliUserAgent);

            using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                var errDetail = ExtractErrorMessage(respText);
                return new ClaudeOAuthExchangeResult(
                    false,
                    $"OAuth 换取令牌失败（HTTP {(int)resp.StatusCode}）：{errDetail}");
            }

            var root = JsonNode.Parse(respText) as JsonObject;
            var accessToken = root?["access_token"]?.GetValue<string>();
            var refreshToken = root?["refresh_token"]?.GetValue<string>();
            long expiresIn = root?["expires_in"]?.GetValue<long>() ?? 28800;

            if (string.IsNullOrWhiteSpace(accessToken))
                return new ClaudeOAuthExchangeResult(false, "OAuth 响应缺少 access_token，请重新授权");

            string? email = root?["account"]?["email_address"]?.GetValue<string>();
            string? accountUuid = root?["account"]?["uuid"]?.GetValue<string>();
            string? orgName = root?["organization"]?["name"]?.GetValue<string>();
            string? orgUuid = root?["organization"]?["uuid"]?.GetValue<string>();
            string subscriptionType = root?["subscription_type"]?.GetValue<string>()
                                      ?? root?["organization"]?["organization_type"]?.GetValue<string>()
                                      ?? "pro";

            long expiresAtMs = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn)).ToUnixTimeMilliseconds();
            var scopesArray = new JsonArray();
            foreach (var s in OfficialScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                scopesArray.Add(s);

            var credentialsDoc = new JsonObject
            {
                ["claudeAiOauth"] = new JsonObject
                {
                    ["accessToken"] = accessToken,
                    ["refreshToken"] = refreshToken ?? "",
                    ["expiresAt"] = expiresAtMs,
                    ["scopes"] = scopesArray,
                    ["subscriptionType"] = subscriptionType,
                },
            };

            JsonObject? oauthAccountNode = null;
            if (!string.IsNullOrWhiteSpace(email) || !string.IsNullOrWhiteSpace(accountUuid))
            {
                oauthAccountNode = new JsonObject
                {
                    ["accountUuid"] = accountUuid ?? "",
                    ["emailAddress"] = email ?? "",
                    ["organizationUuid"] = orgUuid ?? "",
                    ["organizationName"] = orgName ?? "",
                };
            }

            var saved = pluginService.ImportOfficialOAuthCredentials(
                credentialsDoc.ToJsonString(JsonOpts.Default),
                oauthAccountNode,
                email,
                orgName,
                subscriptionType,
                dedicatedProxyAddress,
                officialManagedProxyUrl);
            return new ClaudeOAuthExchangeResult(
                true,
                $"OAuth 认证成功！已登录并保存账号「{saved.Label}」",
                Email: email,
                OrganizationName: orgName,
                SubscriptionType: subscriptionType,
                SavedSnapshot: saved);
        }
        catch (Exception ex)
        {
            AppLog.Error($"[claude-oauth] 交换令牌异常：{ex.Message}", ex);
            return new ClaudeOAuthExchangeResult(false, $"OAuth 请求失败（请检查出站代理网络）：{ex.Message}");
        }
    }

    /// <summary>拉取第三方 API 中转站支持的模型列表（自动兼容 /v1/models 与 /models，支持 Anthropic/OpenAI 格式）。</summary>
    public static async Task<ClaudeProviderModelsResult> FetchModelsAsync(
        string? baseUrl,
        string? authToken,
        HttpClient httpClient,
        CancellationToken ct = default)
    {
        var normalizedBase = NormalizeBaseUrl(baseUrl);
        if (string.IsNullOrEmpty(normalizedBase))
            return new ClaudeProviderModelsResult(false, Array.Empty<string>(), 0, "请先填写有效的 Base URL（如 https://api.example.com）");

        var sw = Stopwatch.StartNew();
        var candidates = normalizedBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? new[] { $"{normalizedBase}/models" }
            : new[] { $"{normalizedBase}/v1/models", $"{normalizedBase}/models" };

        string lastError = "未返回模型列表";
        foreach (var url in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                ApplyAuthHeaders(req, authToken);

                using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)resp.StatusCode}：{ExtractErrorMessage(body)}";
                    continue;
                }

                var models = ParseModelsJson(body);
                if (models.Count > 0)
                {
                    return new ClaudeProviderModelsResult(
                        true,
                        models,
                        (int)Math.Max(1, sw.ElapsedMilliseconds),
                        $"✓ 已获取 {models.Count} 个可用模型（{(int)Math.Max(1, sw.ElapsedMilliseconds)} ms）");
                }

                lastError = "接口返回 200 但未解析到模型 ID";
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        return new ClaudeProviderModelsResult(
            false,
            Array.Empty<string>(),
            (int)Math.Max(1, sw.ElapsedMilliseconds),
            $"获取模型列表失败：{lastError}");
    }

    /// <summary>
    /// 端到端测试 API 中转站访问是否可用：
    /// 1. 探测 /v1/models 验证基础连通性与鉴权；
    /// 2. 向 /v1/messages 发送 1-token 最小握手请求，确认 Anthropic Messages 协议与目标模型路由畅通。
    /// </summary>
    public static async Task<ClaudeProviderTestResult> TestProviderConnectivityAsync(
        ClaudeProviderProfile profile,
        HttpClient httpClient,
        CancellationToken ct = default)
    {
        if (profile.IsOfficialSubscription)
        {
            return new ClaudeProviderTestResult(
                false, 0, null, null,
                "官方订阅模式无需发送 API Key 探活请求（为保护原装 CLI TLS 指纹，请在「连接监控」页检测真实代理出口）");
        }

        var baseUrl = NormalizeBaseUrl(profile.BaseUrl);

        if (string.IsNullOrEmpty(baseUrl))
            return new ClaudeProviderTestResult(false, 0, null, null, "✗ 请先填写有效的 Base URL");

        var sw = Stopwatch.StartNew();

        // 1. 先探测模型目录（顺便拿到可用的测试模型 ID）
        var modelsRes = await FetchModelsAsync(baseUrl, profile.AuthToken, httpClient, ct).ConfigureAwait(false);
        int? modelsCount = modelsRes.Success ? modelsRes.Models.Count : null;

        // 2. 向 /v1/messages 发起最小化 1-token Anthropic Messages 协议实测
        string testModel = profile.ResolveEffectivePrimaryModel()
            ?? profile.SonnetModel
            ?? profile.OpusModel
            ?? profile.FastModel
            ?? modelsRes.Models.FirstOrDefault(m => m.Contains("claude", StringComparison.OrdinalIgnoreCase))
            ?? modelsRes.Models.FirstOrDefault()
            ?? "claude-sonnet-4-5-20250929";

        // 去掉 [1m] 后缀用于标准 messages 探活（避免部分中转站对非官方后缀报 400）
        string cleanTestModel = testModel
            .Replace("[1m]", "", StringComparison.OrdinalIgnoreCase)
            .Replace("[1M]", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        if (string.IsNullOrEmpty(cleanTestModel))
            cleanTestModel = "claude-sonnet-4-5-20250929";

        string messagesUrl = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/messages"
            : $"{baseUrl}/v1/messages";

        try
        {
            var payload = new JsonObject
            {
                ["model"] = cleanTestModel,
                ["max_tokens"] = 1,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "user", ["content"] = "hi" },
                },
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, messagesUrl)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            ApplyAuthHeaders(req, profile.AuthToken);

            using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            int elapsed = (int)Math.Max(1, sw.ElapsedMilliseconds);
            int status = (int)resp.StatusCode;

            if (resp.IsSuccessStatusCode)
            {
                var modelHint = modelsCount.HasValue ? $" · 发现 {modelsCount.Value} 个模型" : "";
                return new ClaudeProviderTestResult(
                    true,
                    elapsed,
                    modelsCount,
                    status,
                    $"✓ 连接与对话鉴权成功（{elapsed} ms · 模型 {cleanTestModel}{modelHint}）");
            }

            var errMsg = ExtractErrorMessage(body);
            // 若模型目录已成功（说明地址和 Token 均有效），仅因默认测试模型名不匹配返回 400/404，给出明确指引
            if (modelsRes.Success && status is 400 or 404)
            {
                return new ClaudeProviderTestResult(
                    true,
                    elapsed,
                    modelsCount,
                    status,
                    $"✓ 端点与 Token 有效（{elapsed} ms · 发现 {modelsCount} 个模型；测试模型 {cleanTestModel} 返回 HTTP {status}：{errMsg}）");
            }

            return new ClaudeProviderTestResult(
                false,
                elapsed,
                modelsCount,
                status,
                $"✗ Messages 接口失败（HTTP {status} · {elapsed} ms）：{errMsg}");
        }
        catch (Exception ex)
        {
            int elapsed = (int)Math.Max(1, sw.ElapsedMilliseconds);
            if (modelsRes.Success)
            {
                return new ClaudeProviderTestResult(
                    false,
                    elapsed,
                    modelsCount,
                    null,
                    $"⚠ /v1/models 已通（{modelsCount} 个模型），但 /v1/messages 请求异常：{ex.Message}");
            }
            return new ClaudeProviderTestResult(
                false,
                elapsed,
                null,
                null,
                $"✗ 连接失败（{elapsed} ms）：{ex.Message}");
        }
    }

    public static IReadOnlyList<string> ParseModelsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectFromArray(JsonElement arr)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var s = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(s) && seen.Add(s)) list.Add(s);
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        string? id = null;
                        if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                            id = idEl.GetString();
                        else if (item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                            id = nameEl.GetString();
                        if (!string.IsNullOrWhiteSpace(id) && seen.Add(id.Trim()))
                            list.Add(id.Trim());
                    }
                }
            }

            if (root.ValueKind == JsonValueKind.Array)
                CollectFromArray(root);
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
                    CollectFromArray(dataEl);
                else if (root.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
                    CollectFromArray(modelsEl);
            }

            // Claude 模型排在前面，其余按字母序
            return list
                .OrderByDescending(m => m.Contains("claude", StringComparison.OrdinalIgnoreCase)
                                        || m.Contains("opus", StringComparison.OrdinalIgnoreCase)
                                        || m.Contains("sonnet", StringComparison.OrdinalIgnoreCase)
                                        || m.Contains("haiku", StringComparison.OrdinalIgnoreCase))
                .ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static string NormalizeBaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }
        return trimmed.TrimEnd('/');
    }

    private static void ApplyAuthHeaders(HttpRequestMessage req, string? authToken)
    {
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        if (!string.IsNullOrWhiteSpace(authToken))
        {
            var token = authToken.Trim();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("x-api-key", token);
        }
    }

    private static string ExtractErrorMessage(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return "无响应正文";
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return TrimSummary(err.GetString());
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                    return TrimSummary(msg.GetString());
            }
            if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                return TrimSummary(m.GetString());
            if (root.TryGetProperty("error_description", out var ed) && ed.ValueKind == JsonValueKind.String)
                return TrimSummary(ed.GetString());
        }
        catch { }
        return TrimSummary(rawBody);
    }

    private static string TrimSummary(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "未知错误";
        var clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 140 ? clean[..140] + "…" : clean;
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
