using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HsBgAI.Ai.Llm
{
    public sealed class LlmResponse
    {
        public bool Ok;
        public string Content = "";
        public string Error = "";
        public int LatencyMs;
        public int PromptTokens;
        public int CompletionTokens;
    }

    /// <summary>
    /// OpenAI 兼容 Chat Completions 客户端（只用 System.Net.Http + Newtonsoft.Json，插件已有依赖）。
    /// 调用是同步阻塞的（游戏主线程），带硬超时；超时/报错由 LlmPolicy 回退到规则逻辑。
    /// </summary>
    public static class LlmClient
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
            // 超时由每次请求的 CancellationTokenSource 控制，避免静态 Timeout 与 CTS 冲突
            return new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        }

        public static LlmResponse Chat(LlmConfig cfg, string system, string user, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            string url = cfg.BaseUrl.TrimEnd('/') + "/chat/completions";
            bool includeThink = true;
            bool includeFormat = true;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                JObject payload = BuildPayload(cfg, system, user, includeThink, includeFormat);
                var (status, body, err) = PostJson(url, cfg.ApiKey, payload, timeoutMs);
                if (status == -1)
                {
                    return new LlmResponse { Ok = false, Error = err, LatencyMs = (int)sw.ElapsedMilliseconds };
                }
                if (status == 400 && body != null)
                {
                    if (includeThink && body.Contains("enable_thinking"))
                    {
                        includeThink = false;
                        continue;
                    }
                    if (includeFormat && body.Contains("response_format"))
                    {
                        includeFormat = false;
                        continue;
                    }
                }
                if (status != 200)
                {
                    return new LlmResponse
                    {
                        Ok = false,
                        Error = $"HTTP {status}: {Truncate(body, 160)}",
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                    };
                }

                try
                {
                    var jo = JObject.Parse(body);
                    var msg = jo.SelectToken("choices[0].message");
                    string content = msg?["content"]?.ToString() ?? "";
                    if (msg?["reasoning_content"] != null && string.IsNullOrWhiteSpace(content))
                    {
                        return new LlmResponse { Ok = false, Error = "只返回了 reasoning_content（思考模式），无 content", LatencyMs = (int)sw.ElapsedMilliseconds };
                    }
                    return new LlmResponse
                    {
                        Ok = true,
                        Content = content.Trim(),
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                        PromptTokens = jo.SelectToken("usage.prompt_tokens")?.Value<int>() ?? 0,
                        CompletionTokens = jo.SelectToken("usage.completion_tokens")?.Value<int>() ?? 0,
                    };
                }
                catch (Exception ex)
                {
                    return new LlmResponse { Ok = false, Error = "响应解析失败: " + ex.Message, LatencyMs = (int)sw.ElapsedMilliseconds };
                }
            }

            return new LlmResponse { Ok = false, Error = "请求参数兼容重试仍失败", LatencyMs = (int)sw.ElapsedMilliseconds };
        }

        private static JObject BuildPayload(LlmConfig cfg, string system, string user, bool includeThink, bool includeFormat)
        {
            var payload = new JObject
            {
                ["model"] = cfg.Model,
                ["messages"] = new JArray
                {
                    new JObject { ["role"] = "system", ["content"] = system },
                    new JObject { ["role"] = "user", ["content"] = user },
                },
                ["temperature"] = 0,
                ["max_tokens"] = cfg.MaxTokens,
            };
            if (includeThink)
                payload["enable_thinking"] = cfg.EnableThinking;
            if (includeFormat)
                payload["response_format"] = new JObject { ["type"] = "json_object" };
            return payload;
        }

        private static (int status, string body, string error) PostJson(string url, string apiKey, JObject payload, int timeoutMs)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                    using (var cts = new CancellationTokenSource(Math.Max(100, timeoutMs)))
                    {
                        // 扔到线程池再同步等待：避免在 Unity 主线程的 SynchronizationContext 上形成死锁，
                        // 同时仍能通过 CTS 在超时后立即放弃。
                        var resp = Task.Run(() => Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token))
                            .ConfigureAwait(false).GetAwaiter().GetResult();
                        string body = Task.Run(() => resp.Content.ReadAsStringAsync())
                            .ConfigureAwait(false).GetAwaiter().GetResult();
                        int code = (int)resp.StatusCode;
                        resp.Dispose();
                        return (code, body, null);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return (-1, null, $"timeout>{timeoutMs}ms");
            }
            catch (AggregateException ae)
            {
                var inner = ae.GetBaseException();
                if (inner is OperationCanceledException) return (-1, null, $"timeout>{timeoutMs}ms");
                return (-1, null, inner.GetType().Name + ": " + Truncate(inner.Message, 120));
            }
            catch (Exception ex)
            {
                return (-1, null, ex.GetType().Name + ": " + Truncate(ex.Message, 120));
            }
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max);
        }
    }
}
