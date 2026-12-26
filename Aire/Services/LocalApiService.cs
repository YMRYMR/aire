using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aire.Data;

namespace Aire.Services
{
    /// <summary>
    /// Hosts Aire's loopback-only local API and forwards validated requests onto the UI thread.
    /// </summary>
    internal sealed class LocalApiService : IDisposable
    {
        public const int DefaultPort = 51234;

        public int EffectivePort { get; private set; } = DefaultPort;

        private readonly IApiCommandHandler _handler;
        private CancellationTokenSource? _listenerCts;
        private Task? _listenerTask;
        private TcpListener? _listener;
        private int _consecutiveInvalidAuthCount;
        private bool _disposed;

        public LocalApiService(IApiCommandHandler handler)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public bool IsRunning => _listenerTask != null && !_listenerTask.IsCompleted;

        /// <summary>
        /// Starts the loopback listener if the service is not already running.
        /// </summary>
        public void Start()
        {
            if (_disposed || IsRunning) return;
            // Guarantee a token exists so the screenshots tool can authenticate immediately after
            // the window appears — even if a previous run wiped the persisted token.
            AppState.EnsureApiAccessToken();
            EffectivePort = AppState.GetApiPort();
            AppLogger.Info("LocalApiService.Start", $"Starting local API listener on 127.0.0.1:{EffectivePort}");
            ApiTraceLog.Record("service", "start", $"Local API listener started on 127.0.0.1:{EffectivePort}", true);
            _listenerCts = new CancellationTokenSource();
            _listenerTask = Task.Run(() => ListenAsync(_listenerCts.Token));
        }

        /// <summary>
        /// Stops the listener and waits for any in-flight accept loop to exit.
        /// </summary>
        public async Task StopAsync()
        {
            if (_disposed) return;
            var cts = _listenerCts;
            var task = _listenerTask;
            _listenerCts = null;
            _listenerTask = null;

            if (cts != null)
                cts.Cancel();
            _listener?.Stop();

            if (task != null)
            {
                try { await task.ConfigureAwait(false); }
                catch (Exception ex) { AppLogger.Warn("LocalApiService.Stop", "Shutdown race while stopping local API", ex); }
            }

            cts?.Dispose();
            ApiTraceLog.Record("service", "stop", "Local API listener stopped", true);
        }

        /// <summary>
        /// Accepts loopback clients one at a time until cancellation or disposal.
        /// </summary>
        /// <param name="token">Cancellation token used to stop the listener loop.</param>
        private async Task ListenAsync(CancellationToken token)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, EffectivePort);
                _listener.Start();
                AppLogger.Info("LocalApiService.Listen", $"Local API listener bound to 127.0.0.1:{EffectivePort}");
            }
            catch (Exception ex)
            {
                AppLogger.Error("LocalApiService.Listen", $"Failed to start local API listener on 127.0.0.1:{EffectivePort}", ex);
                throw;
            }

            while (!token.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    await HandleClientAsync(client, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                        break;
                    AppLogger.Warn("LocalApiService.Listen", "Unexpected listener error", ex);
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                finally
                {
                    client?.Dispose();
                }
            }
        }

        /// <summary>
        /// Reads a single line-delimited JSON request, authenticates it, dispatches it, and writes the JSON response.
        /// </summary>
        /// <param name="client">Connected loopback client.</param>
        /// <param name="token">Cancellation token used for throttling and shutdown.</param>
        internal async Task HandleClientAsync(TcpClient client, CancellationToken token)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
            {
                AutoFlush = true
            };

            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                await WriteResponseAsync(writer, LocalApiResponse.Error("Empty request", "EMPTY_REQUEST")).ConfigureAwait(false);
                return;
            }

            LocalApiRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<LocalApiRequest>(line, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
            catch (Exception ex)
            {
                ApiTraceLog.Record("error", "invalid_json", $"Invalid JSON payload: {ex.GetType().Name}", false);
                await WriteResponseAsync(writer, LocalApiResponse.Error("Invalid JSON payload.", "INVALID_JSON")).ConfigureAwait(false);
                return;
            }

            if (request == null || string.IsNullOrWhiteSpace(request.Method))
            {
                await WriteResponseAsync(writer, LocalApiResponse.Error("Missing method", "MISSING_METHOD")).ConfigureAwait(false);
                return;
            }

            if (!AppState.GetApiAccessEnabled())
            {
                await WriteResponseAsync(writer, LocalApiResponse.Error("Local API access is disabled in Settings", "API_DISABLED")).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorized(request))
            {
                var delayMs = Math.Min(2000, Interlocked.Increment(ref _consecutiveInvalidAuthCount) * 250);
                if (delayMs > 0)
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                ApiTraceLog.Record("auth", request.Method, "Rejected invalid or missing auth token", false);
                await WriteResponseAsync(writer, LocalApiResponse.Error("Missing or invalid auth token", "AUTH_INVALID")).ConfigureAwait(false);
                return;
            }
            Interlocked.Exchange(ref _consecutiveInvalidAuthCount, 0);

            ApiTraceLog.Record("request", request.Method, "Received request", true);
            var response = await DispatchAsync(request, token).ConfigureAwait(false);
            ApiTraceLog.Record(
                response.Ok ? "response" : "error",
                request.Method,
                response.Ok ? "Completed successfully" : (response.ErrorMessage ?? "Request failed"),
                response.Ok,
                response.Ok ? GetTraceDataForLogging(request.Method, response.Result) : null);
            await WriteResponseAsync(writer, response).ConfigureAwait(false);
        }

        /// <summary>
        /// Serializes the response object and writes it as one JSON line back to the caller.
        /// </summary>
        /// <param name="writer">Stream writer bound to the active client connection.</param>
        /// <param name="response">Response payload to serialize.</param>
        internal async Task WriteResponseAsync(StreamWriter writer, LocalApiResponse response)
        {
            var json = JsonSerializer.Serialize(response, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
            await writer.WriteLineAsync(json).ConfigureAwait(false);
        }

        /// <summary>
        /// Routes a validated API method to the corresponding command handler.
        /// </summary>
        /// <param name="request">Parsed local API request.</param>
        /// <param name="token">Cancellation token from the listener loop.</param>
        /// <returns>A normalized local API response.</returns>
        internal async Task<LocalApiResponse> DispatchAsync(LocalApiRequest request, CancellationToken token)
        {
            try
            {
                var method = request.Method?.Trim().ToLowerInvariant() ?? string.Empty;
                return method switch
                {
                    "ping" => LocalApiResponse.OkResult(await _handler.ApiGetStateAsync().ConfigureAwait(false)),
                    "get_state" => LocalApiResponse.OkResult(await _handler.ApiGetStateAsync().ConfigureAwait(false)),
                    "list_methods" => LocalApiResponse.OkResult(BuildMethodCatalog()),
                    "list_windows" => LocalApiResponse.OkResult(WindowCaptureService.ListWindows()),
                    "get_selected_window" => LocalApiResponse.OkResult(WindowCaptureService.GetSelectedWindow()),
                    "select_window" => LocalApiResponse.OkResult(WindowCaptureService.SelectWindow(BuildWindowSelectionRequest(request.Parameters)
                        ?? throw new InvalidOperationException("select_window requires window selection parameters."))),
                    "close_window" => LocalApiResponse.OkResult(WindowCaptureService.CloseWindow(
                        BuildWindowSelectionRequest(request.Parameters)
                        ?? throw new InvalidOperationException("close_window requires window selection parameters."))),
                    "close_selected_window" => LocalApiResponse.OkResult(WindowCaptureService.CloseActiveWindow()),
                    "capture_window" => LocalApiResponse.OkResult(WindowCaptureService.CaptureWindow(
                        BuildWindowSelectionRequest(request.Parameters) ?? new WindowSelectionRequest(),
                        BuildWindowCaptureOptions(request.Parameters))),
                    "capture_selected_window" => LocalApiResponse.OkResult(WindowCaptureService.CaptureSelectedWindow(BuildWindowCaptureOptions(request.Parameters))),
                    "show_main_window" => await VoidToOkAsync(_handler.ShowMainWindowAsync()),
                    "hide_main_window" => await VoidToOkAsync(_handler.HideMainWindowAsync()),
                    "open_settings" => await VoidToOkAsync(_handler.ShowSettingsWindowAsync(GetNullableString(request.Parameters, "tab"))),
                    "open_browser" => await VoidToOkAsync(_handler.ShowBrowserWindowAsync()),
                    "list_providers" => LocalApiResponse.OkResult(await _handler.ApiListProvidersAsync().ConfigureAwait(false)),
                    "compare_models" => LocalApiResponse.OkResult(await _handler.ApiCompareModelsAsync(
                        GetIntList(request.Parameters, "providerIds"), GetComparisonPrompt(request.Parameters), token).ConfigureAwait(false)),
                    "create_provider" => LocalApiResponse.OkResult(await _handler.ApiCreateProviderAsync(
                        GetNullableString(request.Parameters, "name"),
                        GetString(request.Parameters, "type"),
                        GetNullableString(request.Parameters, "apiKey"),
                        GetNullableString(request.Parameters, "baseUrl"),
                        GetString(request.Parameters, "model"),
                        GetBoolOrDefault(request.Parameters, "isEnabled", true),
                        GetNullableString(request.Parameters, "color"),
                        GetBoolOrDefault(request.Parameters, "selectAfterCreate", false),
                        GetNullableInt(request.Parameters, "inheritCredentialsFromProviderId")).ConfigureAwait(false)),
                    "list_conversations" => LocalApiResponse.OkResult(await _handler.ApiListConversationsAsync(GetString(request.Parameters, "search")).ConfigureAwait(false)),
                    "create_conversation" => LocalApiResponse.OkResult(await _handler.ApiCreateConversationAsync(GetString(request.Parameters, "title"), GetNullableInt(request.Parameters, "providerId")).ConfigureAwait(false)),
                    "select_conversation" => LocalApiResponse.OkResult(await _handler.ApiSelectConversationAsync(GetInt(request.Parameters, "conversationId")).ConfigureAwait(false)),
                    "delete_conversation" => LocalApiResponse.OkResult(await _handler.ApiDeleteConversationAsync(GetInt(request.Parameters, "conversationId")).ConfigureAwait(false)),
                    "rename_conversation" => LocalApiResponse.OkResult(await _handler.ApiRenameConversationAsync(GetInt(request.Parameters, "conversationId"), GetString(request.Parameters, "title")).ConfigureAwait(false)),
                    "get_messages" => LocalApiResponse.OkResult(await _handler.ApiGetMessagesAsync(GetInt(request.Parameters, "conversationId")).ConfigureAwait(false)),
                    "set_provider" => LocalApiResponse.OkResult(await _handler.ApiSetProviderAsync(GetInt(request.Parameters, "providerId")).ConfigureAwait(false)),
                    "set_provider_model" => LocalApiResponse.OkResult(await _handler.ApiSetProviderModelAsync(GetInt(request.Parameters, "providerId"), GetString(request.Parameters, "model")).ConfigureAwait(false)),
                    "set_language" => LocalApiResponse.OkResult(await Task.Run(() => { LocalizationService.SetLanguage(GetString(request.Parameters, "languageCode")); return true; }).ConfigureAwait(false)),
                    "set_assistant_mode" => LocalApiResponse.OkResult(await _handler.ApiSetAssistantModeAsync(GetString(request.Parameters, "mode")).ConfigureAwait(false)),
                    "list_assistant_modes" => LocalApiResponse.OkResult(await _handler.ApiListAssistantModesAsync().ConfigureAwait(false)),
                    "list_tool_categories" => LocalApiResponse.OkResult(await _handler.ApiListToolCategoriesAsync().ConfigureAwait(false)),
                    "set_tool_categories" => LocalApiResponse.OkResult(await _handler.ApiSetToolCategoriesAsync(GetStringList(request.Parameters, "categories")).ConfigureAwait(false)),
                    "send_message" => LocalApiResponse.OkResult(await _handler.ApiSendMessageAsync(GetString(request.Parameters, "text"), GetNullableInt(request.Parameters, "conversationId")).ConfigureAwait(false)),
                    "stop_ai" => await VoidToOkAsync(_handler.StopAiAsync()).ConfigureAwait(false),
                    "list_pending_approvals" => LocalApiResponse.OkResult(await _handler.ApiListPendingApprovalsAsync().ConfigureAwait(false)),
                    "wait_for_pending_approval" => LocalApiResponse.OkResult(await WaitForPendingApprovalAsync(
                        () => _handler.ApiGetFirstPendingApprovalAsync(),
                        GetIntOrDefault(request.Parameters, "timeout_seconds", 30),
                        token).ConfigureAwait(false)),
                    "approve_tool_call" => LocalApiResponse.OkResult(await _handler.ApiSetPendingApprovalAsync(GetInt(request.Parameters, "index"), true).ConfigureAwait(false)),
                    "deny_tool_call" => LocalApiResponse.OkResult(await _handler.ApiSetPendingApprovalAsync(GetInt(request.Parameters, "index"), false).ConfigureAwait(false)),
                    "execute_tool" => LocalApiResponse.OkResult(await _handler.ApiExecuteToolAsync(
                        GetString(request.Parameters, "tool"),
                        GetObject(request.Parameters, "parameters"),
                        GetBoolOrDefault(request.Parameters, "wait_for_approval", true),
                        GetIntOrDefault(request.Parameters, "approval_timeout_seconds", 300)).ConfigureAwait(false)),
                    "get_trace" => LocalApiResponse.OkResult(ApiTraceLog.GetSince(GetLong(request.Parameters, "afterId"), GetIntOrDefault(request.Parameters, "limit", 100))),
                    "clear_trace" => LocalApiResponse.OkResult(ClearTrace()),
                    "toggle_sidebar" => LocalApiResponse.OkResult(await _handler.ApiToggleSidebarAsync(
                        GetNullableBool(request.Parameters, "open")).ConfigureAwait(false)),
                    "open_sidebar" => LocalApiResponse.OkResult(await _handler.ApiToggleSidebarAsync(true).ConfigureAwait(false)),
                    "close_sidebar" => LocalApiResponse.OkResult(await _handler.ApiToggleSidebarAsync(false).ConfigureAwait(false)),
                    "toggle_voice_output" => LocalApiResponse.OkResult(await _handler.ApiToggleVoiceOutputAsync(
                        GetNullableBool(request.Parameters, "enabled")).ConfigureAwait(false)),
                    "open_search" => LocalApiResponse.OkResult(await _handler.ApiOpenSearchAsync(
                        GetNullableString(request.Parameters, "query")).ConfigureAwait(false)),
                    "set_search" => LocalApiResponse.OkResult(await _handler.ApiOpenSearchAsync(
                        GetNullableString(request.Parameters, "query")).ConfigureAwait(false)),
                    "navigate_search" => LocalApiResponse.OkResult(await _handler.ApiNavigateSearchAsync(
                        GetString(request.Parameters, "direction")).ConfigureAwait(false)),
                    "search_next" => LocalApiResponse.OkResult(await _handler.ApiNavigateSearchAsync("next").ConfigureAwait(false)),
                    "search_prev" => LocalApiResponse.OkResult(await _handler.ApiNavigateSearchAsync("prev").ConfigureAwait(false)),
                    "close_search" => LocalApiResponse.OkResult(await _handler.ApiCloseSearchAsync().ConfigureAwait(false)),
                    "pin_window" => LocalApiResponse.OkResult(await _handler.ApiPinWindowAsync(
                        GetNullableBool(request.Parameters, "pinned")).ConfigureAwait(false)),
                    "toggle_orchestrator_mode" => LocalApiResponse.OkResult(await _handler.ApiToggleOrchestratorModeAsync(
                        GetNullableBool(request.Parameters, "enabled"),
                        GetNullableInt(request.Parameters, "budget"),
                        GetStringList(request.Parameters, "categories"),
                        GetStringList(request.Parameters, "goals")).ConfigureAwait(false)),
                    "start_orchestrator_mode" => LocalApiResponse.OkResult(await _handler.ApiToggleOrchestratorModeAsync(
                        true,
                        GetNullableInt(request.Parameters, "budget"),
                        GetStringList(request.Parameters, "categories"),
                        GetStringList(request.Parameters, "goals")).ConfigureAwait(false)),
                    "stop_orchestrator_mode" => LocalApiResponse.OkResult(await _handler.ApiToggleOrchestratorModeAsync(false).ConfigureAwait(false)),
                    "set_orchestrator_goals" => LocalApiResponse.OkResult(await _handler.ApiSetOrchestratorGoalsAsync(GetStringList(request.Parameters, "goals") ?? new List<string>()).ConfigureAwait(false)),
                    "toggle_agent_mode" => LocalApiResponse.OkResult(await _handler.ApiToggleAgentModeAsync(
                        GetNullableBool(request.Parameters, "enabled"),
                        GetNullableInt(request.Parameters, "budget"),
                        GetStringList(request.Parameters, "categories")).ConfigureAwait(false)),
                    "start_agent_mode" => LocalApiResponse.OkResult(await _handler.ApiToggleAgentModeAsync(
                        true,
                        GetNullableInt(request.Parameters, "budget"),
                        GetStringList(request.Parameters, "categories")).ConfigureAwait(false)),
                    "stop_agent_mode" => LocalApiResponse.OkResult(await _handler.ApiToggleAgentModeAsync(false).ConfigureAwait(false)),
                    "set_input" => LocalApiResponse.OkResult(await _handler.ApiSetInputAsync(
                        GetString(request.Parameters, "text")).ConfigureAwait(false)),
                    "attach_file" => LocalApiResponse.OkResult(await _handler.ApiAttachFileAsync(
                        GetString(request.Parameters, "filePath")).ConfigureAwait(false)),
                    "remove_attachment" => LocalApiResponse.OkResult(await _handler.ApiRemoveAttachmentAsync().ConfigureAwait(false)),
                    "branch_from_message" => LocalApiResponse.OkResult(await _handler.ApiBranchFromMessageAsync(
                        GetInt(request.Parameters, "messageId")).ConfigureAwait(false)),
                    "branch_conversation" => LocalApiResponse.OkResult(await _handler.ApiBranchConversationAsync(
                        GetInt(request.Parameters, "conversationId"),
                        GetInt(request.Parameters, "upToMessageId")).ConfigureAwait(false)),
                    _ => LocalApiResponse.Error($"Unknown method: {request.Method}", "UNKNOWN_METHOD")
                };
            }
            catch (InvalidOperationException)
            {
                return LocalApiResponse.Error("Invalid local API request.", "INVALID_PARAMS");
            }
            catch (ArgumentException ex)
            {
                return LocalApiResponse.Error(ex.Message, "INVALID_PARAMS");
            }
            catch (Exception ex)
            {
                ApiTraceLog.Record("error", request?.Method ?? "<null>", $"Unexpected local API failure: {ex.GetType().Name}", false);
                return LocalApiResponse.Error("An internal error occurred.", "INTERNAL_ERROR");
            }
        }

        private static async Task<LocalApiResponse> VoidToOkAsync(Task task)
        {
            await task.ConfigureAwait(false);
            return LocalApiResponse.OkResult(true);
        }

        internal static async Task<ApiPendingApproval?> WaitForPendingApprovalAsync(
            Func<Task<ApiPendingApproval?>> getPendingApprovalAsync,
            int timeoutSeconds,
            CancellationToken token,
            int pollIntervalMs = 200)
        {
            timeoutSeconds = Math.Clamp(timeoutSeconds, 1, 3600);
            pollIntervalMs = Math.Clamp(pollIntervalMs, 50, 5000);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            while (!timeoutCts.IsCancellationRequested)
            {
                var pending = await getPendingApprovalAsync().ConfigureAwait(false);
                if (pending != null)
                    return pending;

                try
                {
                    await Task.Delay(pollIntervalMs, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            return null;
        }

        internal static int GetInt(JsonElement? element, string name)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop) &&
                prop.TryGetInt32(out var value))
                return value;
            throw new InvalidOperationException($"Missing or invalid '{name}' parameter.");
        }

        internal static int GetIntOrDefault(JsonElement? element, string name, int defaultValue)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop) &&
                prop.TryGetInt32(out var value))
                return value;
            return defaultValue;
        }

        internal static int? GetNullableInt(JsonElement? element, string name)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value))
                    return value;
                if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var parsed))
                    return parsed;
            }
            return null;
        }

        private static string GetComparisonPrompt(JsonElement? parameters)
        {
            if (parameters is not { ValueKind: JsonValueKind.Object } ||
                !parameters.Value.TryGetProperty("acknowledgeCharges", out var acknowledged) ||
                acknowledged.ValueKind != JsonValueKind.True)
                throw new ArgumentException("acknowledgeCharges must be true; each comparison may incur two or three provider charges.");
            return GetString(parameters, "prompt");
        }

        internal static bool GetBoolOrDefault(JsonElement? element, string name, bool defaultValue)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
                if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var parsed))
                    return parsed;
            }

            return defaultValue;
        }

        internal static bool? GetNullableBool(JsonElement? element, string name)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
                if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var parsed))
                    return parsed;
            }

            return null;
        }

        internal static long GetLong(JsonElement? element, string name)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop) &&
                prop.TryGetInt64(out var value))
                return value;
            return 0;
        }

        internal static string GetString(JsonElement? element, string name)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop))
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    return value!;
            }
            return string.Empty;
        }

        internal static string? GetNullableString(JsonElement? element, string name)
        {
            var value = GetString(element, name);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        internal static List<int> GetIntList(JsonElement? element, string name)
        {
            if (!element.HasValue || element.Value.ValueKind != JsonValueKind.Object ||
                !element.Value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"{name} must be an array of integers.");
            var ids = new List<int>();
            foreach (var item in property.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var value))
                    throw new ArgumentException($"{name} must contain only integers.");
                ids.Add(value);
            }
            return ids;
        }

        internal static List<string>? GetStringList(JsonElement? element, string name)
        {
            if (!element.HasValue ||
                element.Value.ValueKind != JsonValueKind.Object ||
                !element.Value.TryGetProperty(name, out var prop))
                return null;

            if (prop.ValueKind == JsonValueKind.Array)
                return prop.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();

            return null;
        }

        internal static JsonElement GetObject(JsonElement? element, string name)
        {
            if (element.HasValue &&
                element.Value.ValueKind == JsonValueKind.Object &&
                element.Value.TryGetProperty(name, out var prop) &&
                prop.ValueKind == JsonValueKind.Object)
                return prop.Clone();

            using var doc = JsonDocument.Parse("{}");
            return doc.RootElement.Clone();
        }

        internal static object ClearTrace()
        {
            ApiTraceLog.Clear();
            return new { cleared = true };
        }

        /// <summary>
        /// Redacts or trims response payloads before they are copied into the in-memory trace log.
        /// </summary>
        /// <param name="method">Local API method name.</param>
        /// <param name="result">Raw result object returned to the caller.</param>
        /// <returns>A reduced trace payload, or <see langword="null"/> when the result should not be retained.</returns>
        internal static object? GetTraceDataForLogging(string method, object? result)
        {
            if (result == null) return null;

            return method.Trim().ToLowerInvariant() switch
            {
                "execute_tool" => result is ApiToolExecutionResult toolResult
                    ? new
                    {
                        toolResult.Status,
                        toolResult.PendingApprovalIndex,
                        HasDirectory = !string.IsNullOrEmpty(toolResult.DirectoryPath),
                        HasScreenshot = !string.IsNullOrEmpty(toolResult.ScreenshotPath)
                    }
                    : null,
                "capture_window" or "capture_selected_window" => result is WindowCaptureResult captureResult
                    ? new
                    {
                        captureResult.Ok,
                        captureResult.WindowId,
                        captureResult.WindowTitle,
                        captureResult.ProcessName,
                        HasPath = !string.IsNullOrWhiteSpace(captureResult.PngPath),
                        HasBase64 = !string.IsNullOrWhiteSpace(captureResult.PngBase64)
                    }
                    : null,
                "list_windows" => result is IEnumerable<TopLevelWindowInfo> windows
                    ? new { Count = windows.Count() }
                    : null,
                "select_window" or "get_selected_window" => result is TopLevelWindowInfo window
                    ? new
                    {
                        window.WindowId,
                        window.Title,
                        window.ProcessName,
                        window.IsActive,
                        window.IsSelected
                    }
                    : null,
                "send_message" or "compare_models" or "get_messages" or "get_trace" => null,
                _ => result
            };
        }

        private static WindowSelectionRequest? BuildWindowSelectionRequest(JsonElement? parameters)
        {
            var windowId = GetNullableString(parameters, "windowId");
            var exactTitle = GetNullableString(parameters, "exactTitle");
            var titleContains = GetNullableString(parameters, "titleContains");
            var processName = GetNullableString(parameters, "processName");
            var useActiveWindow = GetBoolOrDefault(parameters, "useActiveWindow", false);

            if (string.IsNullOrWhiteSpace(windowId) &&
                string.IsNullOrWhiteSpace(exactTitle) &&
                string.IsNullOrWhiteSpace(titleContains) &&
                string.IsNullOrWhiteSpace(processName) &&
                !useActiveWindow)
                return null;

            return new WindowSelectionRequest
            {
                WindowId = windowId,
                ExactTitle = exactTitle,
                TitleContains = titleContains,
                ProcessName = processName,
                UseActiveWindow = useActiveWindow
            };
        }

        private static WindowCaptureOptions BuildWindowCaptureOptions(JsonElement? parameters)
            => new()
            {
                OutputPath = GetNullableString(parameters, "outputPath"),
                Padding = GetIntOrDefault(parameters, "padding", 16),
                ActivateWindow = GetBoolOrDefault(parameters, "activateWindow", true),
                ReturnBase64 = GetBoolOrDefault(parameters, "returnBase64", false)
            };

        /// <summary>
        /// Validates the bearer-style token supplied with a local API request.
        /// </summary>
        /// <param name="request">Request whose token should be checked.</param>
        /// <returns><see langword="true"/> when the request token matches the current configured token.</returns>
        internal bool IsAuthorized(LocalApiRequest request)
        {
            var expected = AppState.GetApiAccessToken();
            if (string.IsNullOrWhiteSpace(expected))
                return false;

            return string.Equals(request.Token ?? string.Empty, expected, StringComparison.Ordinal);
        }

        private static List<object> BuildMethodCatalog()
        {
            return
            [
                new { method = "ping", description = "Health check and full state snapshot", parameters = Array.Empty<object>() },
                new { method = "get_state", description = "Full application state snapshot", parameters = Array.Empty<object>() },
                new { method = "list_methods", description = "Return this catalog of all available methods", parameters = Array.Empty<object>() },
                new { method = "list_windows", description = "List capturable windows", parameters = Array.Empty<object>() },
                new { method = "get_selected_window", description = "Get the currently selected window", parameters = Array.Empty<object>() },
                new { method = "select_window", description = "Select a window by title or handle", parameters = new[] { new { name = "title", type = "string?", required = false }, new { name = "hwnd", type = "long?", required = false } } },
                new { method = "close_window", description = "Close a window", parameters = new[] { new { name = "title", type = "string?", required = false }, new { name = "hwnd", type = "long?", required = false } } },
                new { method = "close_selected_window", description = "Close the currently selected window", parameters = Array.Empty<object>() },
                new { method = "capture_window", description = "Capture screenshot of a window", parameters = new[] { new { name = "title", type = "string?", required = false }, new { name = "hwnd", type = "long?", required = false }, new { name = "includeTitleBar", type = "bool", required = false } } },
                new { method = "capture_selected_window", description = "Capture the selected window", parameters = new[] { new { name = "includeTitleBar", type = "bool", required = false } } },
                new { method = "show_main_window", description = "Show the main chat window", parameters = Array.Empty<object>() },
                new { method = "hide_main_window", description = "Hide the main chat window", parameters = Array.Empty<object>() },
                new { method = "open_settings", description = "Open settings window", parameters = new[] { new { name = "tab", type = "string?", required = false } } },
                new { method = "open_browser", description = "Open the built-in browser window", parameters = Array.Empty<object>() },
                new { method = "list_providers", description = "List all configured AI providers", parameters = Array.Empty<object>() },
                new { method = "create_provider", description = "Create a new AI provider", parameters = new[] { new { name = "name", type = "string", required = true }, new { name = "type", type = "string", required = true }, new { name = "apiKey", type = "string?", required = false }, new { name = "baseUrl", type = "string?", required = false }, new { name = "model", type = "string", required = true }, new { name = "isEnabled", type = "bool", required = false }, new { name = "color", type = "string?", required = false }, new { name = "selectAfterCreate", type = "bool", required = false }, new { name = "inheritCredentialsFromProviderId", type = "int?", required = false } } },
                new { method = "list_conversations", description = "List conversations", parameters = new[] { new { name = "search", type = "string", required = true } } },
                new { method = "create_conversation", description = "Create a new conversation", parameters = new[] { new { name = "title", type = "string", required = true }, new { name = "providerId", type = "int?", required = false } } },
                new { method = "select_conversation", description = "Select a conversation by ID", parameters = new[] { new { name = "conversationId", type = "int", required = true } } },
                new { method = "delete_conversation", description = "Delete a conversation", parameters = new[] { new { name = "conversationId", type = "int", required = true } } },
                new { method = "rename_conversation", description = "Rename a conversation", parameters = new[] { new { name = "conversationId", type = "int", required = true }, new { name = "title", type = "string", required = true } } },
                new { method = "get_messages", description = "Get messages in a conversation", parameters = new[] { new { name = "conversationId", type = "int", required = true } } },
                new { method = "set_provider", description = "Switch to a different provider", parameters = new[] { new { name = "providerId", type = "int", required = true } } },
                new { method = "set_provider_model", description = "Change the model on a provider", parameters = new[] { new { name = "providerId", type = "int", required = true }, new { name = "model", type = "string", required = true } } },
                new { method = "set_language", description = "Change the UI language", parameters = new[] { new { name = "languageCode", type = "string", required = true } } },
                new { method = "set_assistant_mode", description = "Set the assistant mode", parameters = new[] { new { name = "mode", type = "string", required = true } } },
                new { method = "list_assistant_modes", description = "List available assistant modes", parameters = Array.Empty<object>() },
                new { method = "list_tool_categories", description = "List tool categories and their states", parameters = Array.Empty<object>() },
                new { method = "set_tool_categories", description = "Enable or disable tool categories", parameters = new[] { new { name = "categories", type = "string[]", required = true } } },
                new { method = "send_message", description = "Send a chat message", parameters = new[] { new { name = "text", type = "string", required = true }, new { name = "conversationId", type = "int?", required = false } } },
                new { method = "compare_models", description = "Compare one prompt across two or three configured OpenAI-compatible text providers (each request may use paid tokens)", parameters = new[] { new { name = "providerIds", type = "int[]", required = true }, new { name = "prompt", type = "string", required = true }, new { name = "acknowledgeCharges", type = "bool", required = true } } },
                new { method = "stop_ai", description = "Stop the current AI response", parameters = Array.Empty<object>() },
                new { method = "list_pending_approvals", description = "List pending tool approval requests", parameters = Array.Empty<object>() },
                new { method = "wait_for_pending_approval", description = "Wait for a pending tool approval to appear", parameters = new[] { new { name = "timeout_seconds", type = "int", required = false } } },
                new { method = "approve_tool_call", description = "Approve a pending tool call by index", parameters = new[] { new { name = "index", type = "int", required = true } } },
                new { method = "deny_tool_call", description = "Deny a pending tool call by index", parameters = new[] { new { name = "index", type = "int", required = true } } },
                new { method = "execute_tool", description = "Execute a tool directly", parameters = new[] { new { name = "tool", type = "string", required = true }, new { name = "parameters", type = "object?", required = false }, new { name = "wait_for_approval", type = "bool", required = false }, new { name = "approval_timeout_seconds", type = "int", required = false } } },
                new { method = "get_trace", description = "Get API trace log entries", parameters = new[] { new { name = "afterId", type = "long", required = true }, new { name = "limit", type = "int", required = false } } },
                new { method = "clear_trace", description = "Clear the API trace log", parameters = Array.Empty<object>() },
                new { method = "toggle_sidebar", description = "Toggle the sidebar open or closed", parameters = new[] { new { name = "open", type = "bool?", required = false } } },
                new { method = "open_sidebar", description = "Open the sidebar", parameters = Array.Empty<object>() },
                new { method = "close_sidebar", description = "Close the sidebar", parameters = Array.Empty<object>() },
                new { method = "toggle_voice_output", description = "Toggle voice output on or off", parameters = new[] { new { name = "enabled", type = "bool?", required = false } } },
                new { method = "open_search", description = "Open search with an optional query", parameters = new[] { new { name = "query", type = "string?", required = false } } },
                new { method = "set_search", description = "Set the search query", parameters = new[] { new { name = "query", type = "string?", required = false } } },
                new { method = "navigate_search", description = "Navigate search results", parameters = new[] { new { name = "direction", type = "string", required = true } } },
                new { method = "search_next", description = "Jump to next search result", parameters = Array.Empty<object>() },
                new { method = "search_prev", description = "Jump to previous search result", parameters = Array.Empty<object>() },
                new { method = "close_search", description = "Close the search panel", parameters = Array.Empty<object>() },
                new { method = "pin_window", description = "Pin or unpin the main window", parameters = new[] { new { name = "pinned", type = "bool?", required = false } } },
                new { method = "toggle_orchestrator_mode", description = "Start or stop orchestrator mode", parameters = new[] { new { name = "enabled", type = "bool?", required = false }, new { name = "budget", type = "int?", required = false }, new { name = "categories", type = "string[]", required = false }, new { name = "goals", type = "string[]", required = false } } },
                new { method = "start_orchestrator_mode", description = "Start orchestrator mode", parameters = new[] { new { name = "budget", type = "int?", required = false }, new { name = "categories", type = "string[]", required = false }, new { name = "goals", type = "string[]", required = false } } },
                new { method = "stop_orchestrator_mode", description = "Stop orchestrator mode", parameters = Array.Empty<object>() },
                new { method = "set_orchestrator_goals", description = "Update orchestrator goals mid-session", parameters = new[] { new { name = "goals", type = "string[]", required = true } } },
                new { method = "toggle_agent_mode", description = "Legacy alias for toggle_orchestrator_mode", parameters = new[] { new { name = "enabled", type = "bool?", required = false }, new { name = "budget", type = "int?", required = false }, new { name = "categories", type = "string[]", required = false } } },
                new { method = "start_agent_mode", description = "Legacy alias for start_orchestrator_mode", parameters = new[] { new { name = "budget", type = "int?", required = false }, new { name = "categories", type = "string[]", required = false } } },
                new { method = "stop_agent_mode", description = "Legacy alias for stop_orchestrator_mode", parameters = Array.Empty<object>() },
                new { method = "set_input", description = "Set the input text in the composer", parameters = new[] { new { name = "text", type = "string", required = true } } },
                new { method = "attach_file", description = "Attach a file to the current message", parameters = new[] { new { name = "filePath", type = "string", required = true } } },
                new { method = "remove_attachment", description = "Remove the current file attachment", parameters = Array.Empty<object>() },
                new { method = "branch_from_message", description = "Branch from a specific message in the current conversation", parameters = new[] { new { name = "messageId", type = "int", required = true } } },
                new { method = "branch_conversation", description = "Branch a conversation from a specific message", parameters = new[] { new { name = "conversationId", type = "int", required = true }, new { name = "upToMessageId", type = "int", required = true } } },
            ];
        }

        /// <summary>
        /// Cancels and tears down the local API listener.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _listenerCts?.Cancel();
            _listenerCts?.Dispose();
            _listener?.Stop();
        }
    }

    internal sealed class LocalApiRequest
    {
        [JsonPropertyName("method")]
        public string Method { get; set; } = string.Empty;

        [JsonPropertyName("parameters")]
        public JsonElement? Parameters { get; set; }

        [JsonPropertyName("token")]
        public string? Token { get; set; }
    }

    internal sealed class LocalApiResponse
    {
        public bool Ok { get; set; }
        public object? Result { get; set; }
        public string? ErrorMessage { get; set; }
        public string? ErrorCode { get; set; }

        public static LocalApiResponse OkResult(object? result) => new() { Ok = true, Result = result };
        public static LocalApiResponse Error(string error, string? errorCode = null) => new() { Ok = false, ErrorMessage = error, ErrorCode = errorCode };
    }
}
