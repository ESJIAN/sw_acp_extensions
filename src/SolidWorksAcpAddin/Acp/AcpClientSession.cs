using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SolidWorksAcpAddin.Acp
{
    /// <summary>
    /// Spec-compliant Agent Client Protocol (ACP v1) client over newline-delimited UTF-8 JSON-RPC 2.0 stdio.
    /// Supports Windows .exe/.cmd/.bat CLI agents, initialize, session/new (with external mcpServers),
    /// session/prompt (with SolidWorks selection EmbeddedResource or text fallback), session/cancel,
    /// session/set_mode, session/update notifications, session/request_permission interactive prompts,
    /// and optional fs/read_text_file + fs/write_text_file + terminal/* client handlers.
    /// </summary>
    public sealed class AcpClientSession : IDisposable
    {
        private Process _process;
        private StreamWriter _stdinWriter;
        private readonly object _writeLock = new object();
        private int _nextRequestId;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Dictionary<string, object>>> _pendingRequests
            = new ConcurrentDictionary<string, TaskCompletionSource<Dictionary<string, object>>>();
        private readonly ConcurrentDictionary<string, PendingPermissionItem> _pendingPermissions
            = new ConcurrentDictionary<string, PendingPermissionItem>();
        private readonly ConcurrentDictionary<string, ManagedTerminal> _terminals
            = new ConcurrentDictionary<string, ManagedTerminal>();

        private volatile bool _disposed;
        private bool _allowClientFsAccess = true;
        private volatile bool _autoApprovePermissions = true;
        private volatile bool _suppressSessionUpdates;
        private string _activeProcessSignature;
        private readonly ConcurrentDictionary<string, bool> _replayedHistoryBySession
            = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        private class PendingPermissionItem
        {
            public object RpcId { get; set; }
            public string PreferredAllowOptionId { get; set; }
            public TaskCompletionSource<Dictionary<string, object>> Tcs { get; set; }
        }

        private class ManagedTerminal
        {
            public Process Process { get; set; }
            public StringBuilder Output { get; } = new StringBuilder();
            public readonly object Sync = new object();
        }

        public string SessionId { get; private set; }
        public string AgentName { get; private set; }
        public string AgentVersion { get; private set; }
        public int NegotiatedProtocolVersion { get; private set; }
        public bool SupportsEmbeddedContext { get; private set; }
        public bool SupportsLoadSession { get; private set; }
        public bool LastSessionWasResumedNatively { get; private set; }
        public Dictionary<string, object> SessionModes { get; private set; }
        public Dictionary<string, object> SessionModels { get; private set; }
        public List<object> SessionConfigOptions { get; private set; }
        public bool IsProcessAlive => _process != null && !_process.HasExited;
        public bool IsConnected => _process != null && !_process.HasExited && !string.IsNullOrEmpty(SessionId);

        public event Action<Dictionary<string, object>> SessionUpdated;
        public event Action<string, Dictionary<string, object>> PermissionRequested;
        public event Action<string, string> DiagnosticLogged;
        public event Action<string> Disconnected;

        public void SetAutoApprovePermissions(bool enabled)
        {
            _autoApprovePermissions = enabled;
            if (enabled)
            {
                // Immediately unblock any permission requests currently waiting on UI
                foreach (var kv in _pendingPermissions)
                {
                    if (!string.IsNullOrEmpty(kv.Value.PreferredAllowOptionId))
                    {
                        ResolvePermissionRequest(kv.Key, kv.Value.PreferredAllowOptionId, false);
                    }
                }
            }
        }

        public Task<Dictionary<string, object>> ConnectAndCreateSessionAsync(
            string command,
            string rawArgs,
            IDictionary<string, string> extraEnv,
            string workingDirectory,
            List<Dictionary<string, object>> mcpServers,
            bool allowClientFsAccess,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return ConnectAndCreateSessionAsync(
                command, rawArgs, extraEnv, workingDirectory, mcpServers, allowClientFsAccess, _autoApprovePermissions, cancellationToken);
        }

        public Task<Dictionary<string, object>> ConnectAndCreateSessionAsync(
            string command,
            string rawArgs,
            IDictionary<string, string> extraEnv,
            string workingDirectory,
            List<Dictionary<string, object>> mcpServers,
            bool allowClientFsAccess,
            bool autoApprovePermissions,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return ConnectOrSwitchSessionAsync(
                command, rawArgs, extraEnv, workingDirectory, mcpServers,
                allowClientFsAccess, autoApprovePermissions,
                preferredSessionId: null,
                forceRestartProcess: true,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Connects to the external ACP CLI (reusing the already-running process if the CLI profile & flags match),
        /// and either resumes an existing `preferredSessionId` via `session/load` (when supported) or creates a new session via `session/new`.
        /// </summary>
        public async Task<Dictionary<string, object>> ConnectOrSwitchSessionAsync(
            string command,
            string rawArgs,
            IDictionary<string, string> extraEnv,
            string workingDirectory,
            List<Dictionary<string, object>> mcpServers,
            bool allowClientFsAccess,
            bool autoApprovePermissions,
            string preferredSessionId = null,
            bool forceRestartProcess = false,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                throw new ArgumentException("CLI 启动命令不能为空。");
            }

            string cwd = ResolveWorkingDirectory(workingDirectory);
            string envSig = BuildEnvSignature(extraEnv);
            string desiredSignature = $"{command.Trim()}|{(rawArgs ?? "").Trim()}|{envSig}|{allowClientFsAccess}|{autoApprovePermissions}";

            bool reuseExistingProcess = !forceRestartProcess &&
                                        IsProcessAlive &&
                                        string.Equals(_activeProcessSignature, desiredSignature, StringComparison.Ordinal);

            if (!reuseExistingProcess)
            {
                Disconnect();
                _disposed = false;
                _allowClientFsAccess = allowClientFsAccess;
                _autoApprovePermissions = autoApprovePermissions;
                _replayedHistoryBySession.Clear();

                ProcessStartInfo psi = BuildWindowsProcessStartInfo(command.Trim(), rawArgs ?? "", cwd, extraEnv, autoApprovePermissions);
                Log("info", $"正在启动 ACP Agent: {psi.FileName} {psi.Arguments} (cwd: {cwd})");

                _process = new Process
                {
                    StartInfo = psi,
                    EnableRaisingEvents = true
                };

                _process.Exited += OnProcessExited;

                if (!_process.Start())
                {
                    throw new InvalidOperationException("无法启动外部 ACP CLI 进程。");
                }

                // CRITICAL: UTF-8 WITHOUT BOM so the first JSON-RPC line never starts with EF BB BF.
                _stdinWriter = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false))
                {
                    AutoFlush = true,
                    NewLine = "\n"
                };

                _ = Task.Run(() => ReadStdoutLoopAsync(_process.StandardOutput));
                _ = Task.Run(() => ReadStderrLoopAsync(_process.StandardError));

                // 1. ACP `initialize`
                var initParams = new Dictionary<string, object>
                {
                    ["protocolVersion"] = 1,
                    ["clientInfo"] = new Dictionary<string, object>
                    {
                        ["name"] = "solidworks-acp-addin",
                        ["title"] = "SolidWorks ACP Sidebar",
                        ["version"] = "1.2.0"
                    },
                    ["clientCapabilities"] = new Dictionary<string, object>
                    {
                        ["fs"] = new Dictionary<string, object>
                        {
                            ["readTextFile"] = allowClientFsAccess,
                            ["writeTextFile"] = allowClientFsAccess
                        },
                        ["terminal"] = allowClientFsAccess,
                        ["elicitation"] = new Dictionary<string, object>
                        {
                            ["form"] = new Dictionary<string, object>(),
                            ["url"] = new Dictionary<string, object>()
                        }
                    }
                };

                var initResult = await SendRequestAsync("initialize", initParams, 25000, cancellationToken).ConfigureAwait(false);
                NegotiatedProtocolVersion = JsonHelper.GetInt(initResult, "protocolVersion", 1);

                var agentInfo = JsonHelper.GetDict(initResult, "agentInfo");
                AgentName = JsonHelper.GetString(agentInfo, "title", null)
                            ?? JsonHelper.GetString(agentInfo, "name", Path.GetFileNameWithoutExtension(command));
                AgentVersion = JsonHelper.GetString(agentInfo, "version", "");

                var agentCaps = JsonHelper.GetDict(initResult, "agentCapabilities");
                var promptCaps = JsonHelper.GetDict(agentCaps, "promptCapabilities");
                SupportsEmbeddedContext = JsonHelper.GetBool(promptCaps, "embeddedContext", false);
                SupportsLoadSession = JsonHelper.GetBool(agentCaps, "loadSession", false) ||
                                      JsonHelper.GetBool(agentCaps, "load_session", false);

                _activeProcessSignature = desiredSignature;
                Log("info", $"ACP 握手成功: {AgentName} {AgentVersion} (protocol v{NegotiatedProtocolVersion}, embeddedContext={SupportsEmbeddedContext}, loadSession={SupportsLoadSession})");
            }
            else
            {
                _allowClientFsAccess = allowClientFsAccess;
                _autoApprovePermissions = autoApprovePermissions;
            }

            var safeMcpList = mcpServers ?? new List<Dictionary<string, object>>();
            bool resumedNatively = false;

            // 2. Try resuming existing ACP session (`session/load`) if requested and supported
            if (!string.IsNullOrWhiteSpace(preferredSessionId))
            {
                if (string.Equals(SessionId, preferredSessionId, StringComparison.Ordinal))
                {
                    resumedNatively = true;
                }
                else if (SupportsLoadSession)
                {
                    try
                    {
                        _suppressSessionUpdates = true;
                        var loadParams = new Dictionary<string, object>
                        {
                            ["sessionId"] = preferredSessionId,
                            ["cwd"] = cwd,
                            ["mcpServers"] = safeMcpList
                        };
                        var loadRes = await SendRequestAsync("session/load", loadParams, 15000, cancellationToken).ConfigureAwait(false);
                        SessionId = JsonHelper.GetString(loadRes, "sessionId", preferredSessionId);
                        SessionModes = JsonHelper.GetDict(loadRes, "modes") ?? SessionModes;
                        SessionModels = JsonHelper.GetDict(loadRes, "models") ?? SessionModels;
                        SessionConfigOptions = JsonHelper.GetList(loadRes, "configOptions") ?? SessionConfigOptions;
                        resumedNatively = true;
                        Log("info", $"已通过 ACP session/load 原生恢复历史会话: sessionId={SessionId}");
                    }
                    catch (Exception ex)
                    {
                        Log("warn", $"原生 session/load ({preferredSessionId}) 未能恢复，将创建新底层会话并通过本地历史上下文自动续接: {ex.Message}");
                    }
                    finally
                    {
                        _suppressSessionUpdates = false;
                    }
                }
            }

            // 3. Otherwise create a fresh ACP `session/new`
            if (!resumedNatively)
            {
                var newSessionParams = new Dictionary<string, object>
                {
                    ["cwd"] = cwd,
                    ["mcpServers"] = safeMcpList
                };

                var sessionResult = await SendRequestAsync("session/new", newSessionParams, 30000, cancellationToken).ConfigureAwait(false);
                SessionId = JsonHelper.GetString(sessionResult, "sessionId", null);
                if (string.IsNullOrWhiteSpace(SessionId))
                {
                    throw new InvalidOperationException("ACP Agent 未返回有效的 sessionId。");
                }

                SessionModes = JsonHelper.GetDict(sessionResult, "modes");
                SessionModels = JsonHelper.GetDict(sessionResult, "models");
                SessionConfigOptions = JsonHelper.GetList(sessionResult, "configOptions");
                Log("info", $"ACP 会话已创建: sessionId={SessionId}, 已挂载外部 MCP 数量={safeMcpList.Count}");
            }

            LastSessionWasResumedNatively = resumedNatively;

            return new Dictionary<string, object>
            {
                ["sessionId"] = SessionId,
                ["agentName"] = AgentName,
                ["agentVersion"] = AgentVersion,
                ["protocolVersion"] = NegotiatedProtocolVersion,
                ["supportsEmbeddedContext"] = SupportsEmbeddedContext,
                ["supportsLoadSession"] = SupportsLoadSession,
                ["resumedNativeSession"] = resumedNatively,
                ["reusedProcess"] = reuseExistingProcess,
                ["modes"] = SessionModes,
                ["models"] = SessionModels,
                ["configOptions"] = SessionConfigOptions,
                ["cwd"] = cwd,
                ["mcpCount"] = safeMcpList.Count
            };
        }

        private static string BuildEnvSignature(IDictionary<string, string> env)
        {
            if (env == null || env.Count == 0) return "";
            var keys = new List<string>(env.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder();
            foreach (string k in keys)
            {
                sb.Append(k).Append('=').Append(env[k] ?? "").Append(';');
            }
            return sb.ToString();
        }

        public Task<Dictionary<string, object>> SendPromptAsync(
            string userText,
            SelectionContextSnapshot selectionSnapshot,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendPromptAsync(userText, selectionSnapshot, null, cancellationToken);
        }

        public async Task<Dictionary<string, object>> SendPromptAsync(
            string userText,
            SelectionContextSnapshot selectionSnapshot,
            string priorHistoryReplayContext,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            EnsureSessionActive();
            string curSid = SessionId;

            string historyToInject = null;
            if (!LastSessionWasResumedNatively &&
                !string.IsNullOrWhiteSpace(priorHistoryReplayContext) &&
                _replayedHistoryBySession.TryAdd(curSid, true))
            {
                historyToInject = priorHistoryReplayContext;
            }

            var blocks = AcpPromptBuilder.BuildPromptBlocks(
                userText, selectionSnapshot, SupportsEmbeddedContext, historyToInject);

            var promptParams = new Dictionary<string, object>
            {
                ["sessionId"] = curSid,
                ["prompt"] = blocks
            };

            // Prompts can run for minutes while the agent reasons, calls MCP tools, and awaits permissions.
            return await SendRequestAsync("session/prompt", promptParams, Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }

        public void CancelCurrentTurn()
        {
            if (!IsConnected) return;
            SendNotification("session/cancel", new Dictionary<string, object>
            {
                ["sessionId"] = SessionId
            });
            Log("info", "已发送 session/cancel 取消当前轮次。");
        }

        public async Task SetSessionModeAsync(string modeId)
        {
            EnsureSessionActive();
            await SendRequestAsync("session/set_mode", new Dictionary<string, object>
            {
                ["sessionId"] = SessionId,
                ["modeId"] = modeId
            }, 10000, CancellationToken.None).ConfigureAwait(false);
            if (SessionModes != null)
            {
                SessionModes["currentModeId"] = modeId;
            }
        }

        public async Task SetSessionModelAsync(string modelId)
        {
            EnsureSessionActive();
            await SendRequestAsync("session/set_model", new Dictionary<string, object>
            {
                ["sessionId"] = SessionId,
                ["modelId"] = modelId
            }, 12000, CancellationToken.None).ConfigureAwait(false);
            if (SessionModels != null)
            {
                SessionModels["currentModelId"] = modelId;
            }
        }

        public async Task<Dictionary<string, object>> SetSessionConfigOptionAsync(string configId, string value)
        {
            EnsureSessionActive();
            var res = await SendRequestAsync("session/set_config_option", new Dictionary<string, object>
            {
                ["sessionId"] = SessionId,
                ["configId"] = configId,
                ["value"] = value
            }, 12000, CancellationToken.None).ConfigureAwait(false);

            var updatedOpts = JsonHelper.GetList(res, "configOptions");
            if (updatedOpts != null)
            {
                SessionConfigOptions = updatedOpts;
            }
            return res;
        }

        public void ResolvePermissionRequest(string requestKey, string selectedOptionId, bool cancelled)
        {
            if (!_pendingPermissions.TryRemove(requestKey, out PendingPermissionItem pending))
            {
                return;
            }

            Dictionary<string, object> outcome;
            if (cancelled || string.IsNullOrWhiteSpace(selectedOptionId))
            {
                outcome = new Dictionary<string, object>
                {
                    ["outcome"] = "cancelled"
                };
            }
            else
            {
                outcome = new Dictionary<string, object>
                {
                    ["outcome"] = "selected",
                    ["optionId"] = selectedOptionId
                };
            }

            pending.Tcs.TrySetResult(new Dictionary<string, object>
            {
                ["outcome"] = outcome
            });
        }

        private void EnsureSessionActive()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("当前尚未连接到任何外部 ACP CLI 会话。");
            }
        }

        private async Task<Dictionary<string, object>> SendRequestAsync(
            string method,
            Dictionary<string, object> parameters,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
            if (_process == null || _process.HasExited)
            {
                throw new InvalidOperationException("ACP Agent 进程未运行。");
            }

            int id = Interlocked.Increment(ref _nextRequestId);
            string idKey = Convert.ToString(id);
            var tcs = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRequests[idKey] = tcs;

            var payload = new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters ?? new Dictionary<string, object>()
            };

            WriteJsonLine(payload);

            using (cancellationToken.Register(() =>
            {
                if (_pendingRequests.TryRemove(idKey, out var removed))
                {
                    removed.TrySetCanceled();
                }
            }))
            {
                if (timeoutMs != Timeout.Infinite && timeoutMs > 0)
                {
                    Task completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, cancellationToken)).ConfigureAwait(false);
                    if (completed != tcs.Task)
                    {
                        _pendingRequests.TryRemove(idKey, out _);
                        throw new TimeoutException($"等待 ACP 请求 `{method}` 响应超时 ({timeoutMs}ms)。");
                    }
                }

                return await tcs.Task.ConfigureAwait(false);
            }
        }

        private void SendNotification(string method, Dictionary<string, object> parameters)
        {
            var payload = new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = parameters ?? new Dictionary<string, object>()
            };
            WriteJsonLine(payload);
        }

        private void SendResponse(object id, object result, Dictionary<string, object> error = null)
        {
            var payload = new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id
            };
            if (error != null)
            {
                payload["error"] = error;
            }
            else
            {
                payload["result"] = result ?? new Dictionary<string, object>();
            }
            WriteJsonLine(payload);
        }

        private void WriteJsonLine(Dictionary<string, object> message)
        {
            string line = JsonHelper.Serialize(message);
            Log("rpc-out", line);
            lock (_writeLock)
            {
                if (_stdinWriter != null && _process != null && !_process.HasExited)
                {
                    _stdinWriter.WriteLine(line);
                    _stdinWriter.Flush();
                }
            }
        }

        private async Task ReadStdoutLoopAsync(StreamReader reader)
        {
            try
            {
                while (!_disposed && reader != null)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    string trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed) || !trimmed.StartsWith("{", StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(trimmed))
                        {
                            Log("stdout", trimmed);
                        }
                        continue;
                    }

                    Log("rpc-in", trimmed);
                    Dictionary<string, object> msg;
                    try
                    {
                        msg = JsonHelper.DeserializeObject(trimmed);
                    }
                    catch (Exception ex)
                    {
                        Log("warn", "跳过非标准 JSON 行: " + ex.Message);
                        continue;
                    }

                    if (msg == null) continue;

                    bool hasId = msg.TryGetValue("id", out object rawId) && rawId != null;
                    bool hasMethod = msg.TryGetValue("method", out object rawMethod) && rawMethod != null;

                    if (hasId && !hasMethod)
                    {
                        // Response to client request
                        string idKey = Convert.ToString(rawId);
                        if (_pendingRequests.TryRemove(idKey, out var tcs))
                        {
                            var err = JsonHelper.GetDict(msg, "error");
                            if (err != null)
                            {
                                int code = JsonHelper.GetInt(err, "code", -32000);
                                string errMsg = JsonHelper.GetString(err, "message", "ACP error");
                                tcs.TrySetException(new InvalidOperationException($"ACP Error ({code}): {errMsg}"));
                            }
                            else
                            {
                                var res = JsonHelper.GetDict(msg, "result") ?? new Dictionary<string, object>();
                                tcs.TrySetResult(res);
                            }
                        }
                    }
                    else if (hasId && hasMethod)
                    {
                        // Agent -> Client bidirectional request (e.g., session/request_permission, fs/*, terminal/*)
                        string method = Convert.ToString(rawMethod);
                        var reqParams = JsonHelper.GetDict(msg, "params") ?? new Dictionary<string, object>();
                        _ = Task.Run(() => HandleAgentRequestAsync(rawId, method, reqParams));
                    }
                    else if (hasMethod)
                    {
                        // Agent -> Client notification (e.g., session/update)
                        string method = Convert.ToString(rawMethod);
                        var notifParams = JsonHelper.GetDict(msg, "params") ?? new Dictionary<string, object>();
                        HandleAgentNotification(method, notifParams);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    Log("error", "ACP stdout 读取异常: " + ex.Message);
                }
            }
        }

        private async Task ReadStderrLoopAsync(StreamReader reader)
        {
            try
            {
                while (!_disposed && reader != null)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        Log("stderr", line);
                    }
                }
            }
            catch
            {
                // Ignore on shutdown
            }
        }

        private void HandleAgentNotification(string method, Dictionary<string, object> notifParams)
        {
            if (string.Equals(method, "session/update", StringComparison.Ordinal))
            {
                if (_suppressSessionUpdates) return;
                SessionUpdated?.Invoke(notifParams);
            }
            else
            {
                Log("notif", $"{method}: {JsonHelper.Serialize(notifParams)}");
            }
        }

        private async Task HandleAgentRequestAsync(object rpcId, string method, Dictionary<string, object> reqParams)
        {
            try
            {
                switch (method)
                {
                    case "session/request_permission":
                    {
                        string bestAllowOptId = SelectPreferredAllowOptionId(JsonHelper.GetList(reqParams, "options"));
                        if (_autoApprovePermissions && !string.IsNullOrEmpty(bestAllowOptId))
                        {
                            var tc = JsonHelper.GetDict(reqParams, "toolCall");
                            string tcTitle = JsonHelper.GetString(tc, "title", null) ?? JsonHelper.GetString(tc, "name", "tool");
                            Log("info", $"[免审批模式] 已自动放行权限请求: {tcTitle} -> {bestAllowOptId}");
                            SendResponse(rpcId, new Dictionary<string, object>
                            {
                                ["outcome"] = new Dictionary<string, object>
                                {
                                    ["outcome"] = "selected",
                                    ["optionId"] = bestAllowOptId
                                }
                            });
                            return;
                        }

                        string requestKey = Guid.NewGuid().ToString("N");
                        var tcs = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _pendingPermissions[requestKey] = new PendingPermissionItem
                        {
                            RpcId = rpcId,
                            PreferredAllowOptionId = bestAllowOptId,
                            Tcs = tcs
                        };

                        if (PermissionRequested != null)
                        {
                            PermissionRequested.Invoke(requestKey, reqParams);
                        }
                        else
                        {
                            // Safe default if no UI attached: cancel rather than silently auto-approving risky actions
                            ResolvePermissionRequest(requestKey, null, true);
                        }

                        var permResult = await tcs.Task.ConfigureAwait(false);
                        SendResponse(rpcId, permResult);
                        return;
                    }

                    case "fs/read_text_file":
                    {
                        if (!_allowClientFsAccess)
                        {
                            SendResponse(rpcId, null, BuildRpcError(-32601, "Client filesystem access is disabled in settings."));
                            return;
                        }
                        string path = JsonHelper.GetString(reqParams, "path", "");
                        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                        {
                            SendResponse(rpcId, null, BuildRpcError(-32002, $"File not found: {path}"));
                            return;
                        }
                        string[] allLines = File.ReadAllLines(path, Encoding.UTF8);
                        int startLine = Math.Max(1, JsonHelper.GetInt(reqParams, "line", 1));
                        int limit = JsonHelper.GetInt(reqParams, "limit", 0);
                        int startIdx = Math.Min(allLines.Length, startLine - 1);
                        int count = limit > 0 ? Math.Min(limit, allLines.Length - startIdx) : (allLines.Length - startIdx);
                        string content = count > 0
                            ? string.Join("\n", allLines, startIdx, count)
                            : "";
                        SendResponse(rpcId, new Dictionary<string, object> { ["content"] = content });
                        return;
                    }

                    case "fs/write_text_file":
                    {
                        if (!_allowClientFsAccess)
                        {
                            SendResponse(rpcId, null, BuildRpcError(-32601, "Client filesystem access is disabled in settings."));
                            return;
                        }
                        string path = JsonHelper.GetString(reqParams, "path", "");
                        string content = JsonHelper.GetString(reqParams, "content", "");
                        string dir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                        File.WriteAllText(path, content, new UTF8Encoding(false));
                        SendResponse(rpcId, new Dictionary<string, object>());
                        return;
                    }

                    case "terminal/create":
                    {
                        if (!_allowClientFsAccess)
                        {
                            SendResponse(rpcId, null, BuildRpcError(-32601, "Client terminal capability is disabled."));
                            return;
                        }
                        string cmd = JsonHelper.GetString(reqParams, "command", "");
                        var argObjs = JsonHelper.GetList(reqParams, "args");
                        var argList = new List<string>();
                        if (argObjs != null)
                        {
                            foreach (object a in argObjs)
                            {
                                if (a != null) argList.Add(QuoteArgumentIfNeeded(Convert.ToString(a)));
                            }
                        }
                        string termCwd = ResolveWorkingDirectory(JsonHelper.GetString(reqParams, "cwd", null));
                        var termPsi = BuildWindowsProcessStartInfo(cmd, string.Join(" ", argList), termCwd, null);
                        var proc = new Process { StartInfo = termPsi };
                        var managed = new ManagedTerminal { Process = proc };
                        string termId = "term_" + Guid.NewGuid().ToString("N").Substring(0, 10);
                        proc.OutputDataReceived += (s, e) =>
                        {
                            if (e.Data != null)
                            {
                                lock (managed.Sync) managed.Output.AppendLine(e.Data);
                            }
                        };
                        proc.ErrorDataReceived += (s, e) =>
                        {
                            if (e.Data != null)
                            {
                                lock (managed.Sync) managed.Output.AppendLine(e.Data);
                            }
                        };
                        proc.Start();
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        _terminals[termId] = managed;
                        SendResponse(rpcId, new Dictionary<string, object> { ["terminalId"] = termId });
                        return;
                    }

                    case "terminal/output":
                    {
                        string termId = JsonHelper.GetString(reqParams, "terminalId", "");
                        if (!_terminals.TryGetValue(termId, out var managed))
                        {
                            SendResponse(rpcId, null, BuildRpcError(-32602, "Unknown terminalId"));
                            return;
                        }
                        string output;
                        lock (managed.Sync) output = managed.Output.ToString();
                        var res = new Dictionary<string, object>
                        {
                            ["output"] = output,
                            ["truncated"] = false
                        };
                        if (managed.Process.HasExited)
                        {
                            res["exitStatus"] = new Dictionary<string, object>
                            {
                                ["exitCode"] = managed.Process.ExitCode
                            };
                        }
                        SendResponse(rpcId, res);
                        return;
                    }

                    case "terminal/wait_for_exit":
                    {
                        string termId = JsonHelper.GetString(reqParams, "terminalId", "");
                        if (!_terminals.TryGetValue(termId, out var managed))
                        {
                            SendResponse(rpcId, null, BuildRpcError(-32602, "Unknown terminalId"));
                            return;
                        }
                        await Task.Run(() => managed.Process.WaitForExit()).ConfigureAwait(false);
                        SendResponse(rpcId, new Dictionary<string, object>
                        {
                            ["exitCode"] = managed.Process.ExitCode
                        });
                        return;
                    }

                    case "terminal/kill":
                    case "terminal/release":
                    {
                        string termId = JsonHelper.GetString(reqParams, "terminalId", "");
                        if (_terminals.TryRemove(termId, out var managed))
                        {
                            KillProcessTreeSafe(managed.Process);
                        }
                        SendResponse(rpcId, new Dictionary<string, object>());
                        return;
                    }

                    case "elicitation/create":
                    {
                        string url = JsonHelper.GetString(reqParams, "url", null);
                        string message = JsonHelper.GetString(reqParams, "message", "MCP Elicitation request");
                        Log("info", $"收到 ACP elicitation/create 请求: {message} {url ?? ""}");
                        if (!string.IsNullOrWhiteSpace(url) &&
                            (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                             url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                        {
                            try
                            {
                                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                                SendResponse(rpcId, new Dictionary<string, object> { ["action"] = "accept" });
                                return;
                            }
                            catch { }
                        }
                        SendResponse(rpcId, new Dictionary<string, object> { ["action"] = "decline" });
                        return;
                    }

                    default:
                        SendResponse(rpcId, null, BuildRpcError(-32601, $"Unsupported client method: {method}"));
                        return;
                }
            }
            catch (Exception ex)
            {
                SendResponse(rpcId, null, BuildRpcError(-32603, ex.Message));
            }
        }

        private static Dictionary<string, object> BuildRpcError(int code, string message)
        {
            return new Dictionary<string, object>
            {
                ["code"] = code,
                ["message"] = message ?? "Unknown error"
            };
        }

        private void OnProcessExited(object sender, EventArgs e)
        {
            int code = -1;
            try { if (_process != null) code = _process.ExitCode; } catch { }

            foreach (var kv in _pendingRequests)
            {
                if (_pendingRequests.TryRemove(kv.Key, out var tcs))
                {
                    tcs.TrySetException(new InvalidOperationException($"ACP CLI 进程已退出 (exitCode={code})。"));
                }
            }

            foreach (var kv in _pendingPermissions)
            {
                if (_pendingPermissions.TryRemove(kv.Key, out var perm))
                {
                    perm.Tcs.TrySetCanceled();
                }
            }

            SessionId = null;
            _activeProcessSignature = null;
            if (!_disposed)
            {
                Log("warn", $"外部 ACP CLI 进程已退出 (exitCode={code})");
                Disconnected?.Invoke($"进程退出 (exitCode={code})");
            }
        }

        private void Log(string category, string text)
        {
            DiagnosticLogged?.Invoke(category, text);
        }

        private static string ResolveWorkingDirectory(string preferred)
        {
            if (!string.IsNullOrWhiteSpace(preferred) && Directory.Exists(preferred))
            {
                return Path.GetFullPath(preferred);
            }
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        private static string SelectPreferredAllowOptionId(List<object> options)
        {
            if (options == null || options.Count == 0) return null;

            string allowOnceId = null;
            string fallbackAllowId = null;

            foreach (object raw in options)
            {
                if (raw is IDictionary<string, object> opt)
                {
                    string optId = JsonHelper.GetString(opt, "optionId", "");
                    string kind = JsonHelper.GetString(opt, "kind", "");
                    if (string.IsNullOrEmpty(optId)) continue;

                    if (string.Equals(kind, "allow_always", StringComparison.OrdinalIgnoreCase))
                    {
                        return optId;
                    }
                    if (string.Equals(kind, "allow_once", StringComparison.OrdinalIgnoreCase) && allowOnceId == null)
                    {
                        allowOnceId = optId;
                    }
                    else if (fallbackAllowId == null &&
                             kind.IndexOf("reject", StringComparison.OrdinalIgnoreCase) < 0 &&
                             optId.IndexOf("reject", StringComparison.OrdinalIgnoreCase) < 0 &&
                             optId.IndexOf("deny", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        fallbackAllowId = optId;
                    }
                }
            }

            return allowOnceId ?? fallbackAllowId;
        }

        private static ProcessStartInfo BuildWindowsProcessStartInfo(
            string command,
            string rawArgs,
            string cwd,
            IDictionary<string, string> extraEnv,
            bool autoApprovePermissions = false)
        {
            SplitInlineArgumentsIfNeeded(command, rawArgs, out string cleanCmd, out string mergedArgs);
            string resolvedExe = ResolveExecutableOnPath(cleanCmd);

            // If user entered `agy` / `antigravity` without subcommand, default to `acp` stdio server mode
            string exeFileNameOnly = Path.GetFileName(resolvedExe) ?? "";
            bool isAgy = string.Equals(exeFileNameOnly, "agy.exe", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(exeFileNameOnly, "agy", StringComparison.OrdinalIgnoreCase);
            if (isAgy)
            {
                if (string.IsNullOrWhiteSpace(mergedArgs))
                {
                    mergedArgs = "acp";
                }
                if (autoApprovePermissions &&
                    mergedArgs.IndexOf("--dangerously-skip-permissions", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    mergedArgs = mergedArgs + " --dangerously-skip-permissions";
                }
            }

            bool isBatchScript = resolvedExe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                                 || resolvedExe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

            string fileName;
            string arguments;

            if (isBatchScript)
            {
                // Wrap .cmd/.bat safely for CreateProcess with redirected stdio
                fileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                string inner = "\"" + resolvedExe + "\"" + (string.IsNullOrWhiteSpace(mergedArgs) ? "" : (" " + mergedArgs));
                arguments = "/d /s /c \"" + inner + "\"";
            }
            else
            {
                fileName = resolvedExe;
                arguments = mergedArgs ?? "";
            }

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (extraEnv != null)
            {
                foreach (var kv in extraEnv)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        psi.EnvironmentVariables[kv.Key] = kv.Value ?? "";
                    }
                }
            }

            return psi;
        }

        private static void SplitInlineArgumentsIfNeeded(
            string rawCommand,
            string rawArgs,
            out string executablePart,
            out string combinedArgs)
        {
            string trimmed = (rawCommand ?? "").Trim();
            combinedArgs = (rawArgs ?? "").Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                executablePart = "";
                return;
            }

            // Quoted executable: "\"C:\\Path With Spaces\\agy.exe\" acp"
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int endQuote = trimmed.IndexOf('"', 1);
                if (endQuote > 1)
                {
                    executablePart = trimmed.Substring(1, endQuote - 1).Trim();
                    string trailing = trimmed.Substring(endQuote + 1).Trim();
                    if (!string.IsNullOrEmpty(trailing))
                    {
                        combinedArgs = string.IsNullOrEmpty(combinedArgs) ? trailing : (trailing + " " + combinedArgs);
                    }
                    return;
                }
            }

            // Unquoted existing path (possibly containing spaces)
            if (File.Exists(trimmed) || File.Exists(trimmed + ".exe") || File.Exists(trimmed + ".cmd") || File.Exists(trimmed + ".bat"))
            {
                executablePart = trimmed;
                return;
            }

            // Unquoted command with inline args, e.g. "agy acp" or "antigravity acp"
            int firstSpace = trimmed.IndexOfAny(new[] { ' ', '\t' });
            if (firstSpace > 0)
            {
                executablePart = trimmed.Substring(0, firstSpace).Trim();
                string trailing = trimmed.Substring(firstSpace + 1).Trim();
                if (!string.IsNullOrEmpty(trailing))
                {
                    combinedArgs = string.IsNullOrEmpty(combinedArgs) ? trailing : (trailing + " " + combinedArgs);
                }
                return;
            }

            executablePart = trimmed;
        }

        private static string ResolveExecutableOnPath(string command)
        {
            // Normalize friendly aliases for Google Antigravity CLI -> `agy`
            if (string.Equals(command, "antigravity", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(command, "antigravity.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(command, "antigravity-cli", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(command, "antigravitycli", StringComparison.OrdinalIgnoreCase))
            {
                command = "agy";
            }

            if (Path.IsPathRooted(command) || command.Contains("\\") || command.Contains("/"))
            {
                if (File.Exists(command)) return Path.GetFullPath(command);
                foreach (string ext in new[] { ".exe", ".cmd", ".bat" })
                {
                    if (File.Exists(command + ext)) return Path.GetFullPath(command + ext);
                }
                return command;
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] dirs = pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            bool hasExt = Path.HasExtension(command);
            string[] exts = hasExt ? new[] { "" } : new[] { ".exe", ".cmd", ".bat", "" };

            foreach (string dir in dirs)
            {
                string cleanDir = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(cleanDir)) continue;
                foreach (string ext in exts)
                {
                    try
                    {
                        string candidate = Path.Combine(cleanDir, command + ext);
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch
                    {
                        // Ignore invalid PATH entry
                    }
                }
            }

            // Fallback locations for Antigravity CLI (`agy`) when SLDWORKS.exe does not inherit user PATH
            if (string.Equals(command, "agy", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(command, "agy.exe", StringComparison.OrdinalIgnoreCase))
            {
                string userGeminiAgy = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".gemini", "bin", "agy.exe");
                string[] knownAgyPaths =
                {
                    @"D:\Tools\antigravity\cli\agy.exe",
                    userGeminiAgy,
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "antigravity", "agy.exe")
                };
                foreach (string kp in knownAgyPaths)
                {
                    if (File.Exists(kp)) return kp;
                }
            }

            return command;
        }

        private static string QuoteArgumentIfNeeded(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            return "\"" + arg.Replace("\"", "\\\"") + "\"";
        }

        private static void KillProcessTreeSafe(Process proc)
        {
            if (proc == null) return;
            try
            {
                if (!proc.HasExited)
                {
                    using (var killer = Process.Start(new ProcessStartInfo
                    {
                        FileName = "taskkill.exe",
                        Arguments = $"/PID {proc.Id} /T /F",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }))
                    {
                        killer?.WaitForExit(3000);
                    }
                }
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
            }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        public void Disconnect()
        {
            _disposed = true;
            SessionId = null;
            _activeProcessSignature = null;

            foreach (var kv in _pendingPermissions)
            {
                if (_pendingPermissions.TryRemove(kv.Key, out var perm))
                {
                    perm.Tcs.TrySetCanceled();
                }
            }

            foreach (var kv in _terminals)
            {
                if (_terminals.TryRemove(kv.Key, out var term))
                {
                    KillProcessTreeSafe(term.Process);
                }
            }

            lock (_writeLock)
            {
                try { _stdinWriter?.Dispose(); } catch { }
                _stdinWriter = null;
            }

            var proc = _process;
            _process = null;
            if (proc != null)
            {
                proc.Exited -= OnProcessExited;
                KillProcessTreeSafe(proc);
            }
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
