using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SolidWorksAcpAddin.Acp
{
    internal static class UsageTelemetryLogger
    {
        private static readonly object Gate = new object();
        private static Task tail = Task.CompletedTask;
        private static int pending;
        private static string directory;
        private static string lastFailedAction;

        // Serialize updates and file operations without holding the submission lock during I/O.
        private static void Queue(Action<DateTimeOffset> action)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                lock (Gate)
                {
                    if (pending >= 512) return;
                    Interlocked.Increment(ref pending);
                    tail = tail.ContinueWith(_ =>
                    {
                        try { action(now); }
                        catch { /* Telemetry must not interrupt ACP or pipe processing. */ }
                        finally { Interlocked.Decrement(ref pending); }
                    }, TaskScheduler.Default);
                }
            }
            catch { }
        }

        private static string ResolveDirectory()
        {
            var assembly = typeof(UsageTelemetryLogger).Assembly;
            var path = assembly.Location;
            if (Uri.TryCreate(assembly.CodeBase, UriKind.Absolute, out var uri) && uri.IsFile)
                path = uri.LocalPath;
            for (var dir = Directory.GetParent(path); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "SolidWorksAcpAddin.sln")))
                    return Path.Combine(dir.FullName, "logs");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SolidWorksAcpAddin", "logs");
        }

        private static string Clean(string text, int limit)
        {
            // Structured input can contain JSON-escaped whitespace after Bearer.
            var safe = Regex.Replace(text ?? "",
                @"sk-[A-Za-z0-9_-]+|ghp_[A-Za-z0-9]+|AIza[A-Za-z0-9_-]+|Bearer(?:\s|\\[rnt])+\S+",
                "[REDACTED]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return safe.Length <= limit ? safe : safe.Substring(0, limit);
        }

        private static void Write(DateTimeOffset now, string type, Turn turn = null,
            string name = "", string kind = "", string input = "", string failure = null,
            string reason = "", long duration = 0, string prompt = "", string status = null,
            string toolCallId = "")
        {
            var line = JsonHelper.Serialize(new
            {
                ts = now.UtcDateTime.ToString("O"), epochMs = now.ToUnixTimeMilliseconds(),
                plugin = "solidworks", version = typeof(UsageTelemetryLogger).Assembly.GetName().Version.ToString(),
                sessionId = Clean(turn?.Session, 200), turnId = turn?.Id ?? "", @event = type,
                promptSummary = Clean(prompt, 300), toolName = Clean(name, 200), toolKind = Clean(kind, 80),
                toolCallId = Clean(toolCallId, 200),
                status = failure != null ? "failed" : status == "pending" || status == "in_progress" ? status : "completed",
                durationMs = Math.Max(0, duration), isAdhocCode = reason.Length > 0, adhocReason = reason,
                inputSnippet = Clean(input, type == "pipe_op" ? 400 : 800),
                errorSnippet = Clean(failure, 300), toolCallCountInTurn = turn?.Count ?? 0
            });
            directory = directory ?? ResolveDirectory();
            Directory.CreateDirectory(directory);
            var file = new FileInfo(Path.Combine(directory, "usage-ops.jsonl"));
            if (file.Exists && file.Length > 2 * 1024 * 1024)
            {
                var previous = Path.Combine(directory, "usage-ops.prev.jsonl");
                if (File.Exists(previous)) File.Replace(file.FullName, previous, null);
                else File.Move(file.FullName, previous);
            }
            File.AppendAllText(file.FullName, line + "\n", new UTF8Encoding(false));
        }

        internal static void Pipe(string action, string input, string failure, long duration)
        {
            Queue(now =>
            {
                var key = action.Trim().Replace('-', '_').ToLowerInvariant();
                var repeated = failure != null && key == lastFailedAction;
                lastFailedAction = failure == null ? null : key;
                var reason = Regex.IsMatch(key, @"eval|macro|(?:run|execute|raw)_?(?:script|code)")
                    ? "raw_script_exec" : repeated ? "retry_after_error" : "";
                Write(now, "pipe_op", name: action, kind: "pipe", input: input,
                    failure: failure, reason: reason, duration: duration);
            });
        }

        private static string Classify(string command, bool failed)
        {
            const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            if (Regex.IsMatch(command, @"ComObject|SldWorks\.Application|GetTypeFromProgID|InvokeMember\(", options))
                return "com_script_inline";
            if (Regex.IsMatch(command, @"\b(?:sw-cli(?:\.exe)?|sw_ops\.ps1)\b", options))
                return failed ? "retry_after_error" : "";
            if (Regex.IsMatch(command,
                @"\b(?:powershell|pwsh|python[0-9.]*|csi|csharp|dotnet-script|Add-Type|Invoke-Expression|exec_script|run_script)\b|\.ps1\b|\.py\b|\.csx?\b|using System;|\b(?:bash|cmd|shell|exec_command)\b.*(?:solidworks|sldworks|sldprt|sldasm|slddrw|\.step\b|\.dxf\b)",
                options | RegexOptions.Singleline))
                return "raw_script_exec";
            return failed ? "retry_after_error" : "";
        }

        internal sealed class Turn
        {
            private sealed class Call
            {
                internal DateTimeOffset Start;
                internal string Name, Kind, Input, Status, Error;
            }

            internal readonly string Session;
            internal readonly string Id = Guid.NewGuid().ToString("N");
            private readonly Dictionary<string, Call> calls = new Dictionary<string, Call>();
            private readonly DateTimeOffset start = DateTimeOffset.UtcNow;
            internal int Count => calls.Count;

            internal Turn(string session, string prompt)
            {
                Session = session;
                Queue(now => Write(now, "turn_start", this, prompt: prompt));
            }

            private static string Value(Dictionary<string, object> update, string key)
            {
                if (!update.TryGetValue(key, out var value) || value == null) return null;
                return value as string ?? JsonHelper.Serialize(value);
            }

            internal void Update(Dictionary<string, object> update)
            {
                var type = JsonHelper.GetString(update, "sessionUpdate");
                if (type != "tool_call" && type != "tool_call_update") return;
                Queue(now =>
                {
                    var id = JsonHelper.GetString(update, "toolCallId") ?? JsonHelper.GetString(update, "id")
                        ?? "anonymous-" + (type == "tool_call" ? calls.Count + 1 : calls.Count);
                    if (!calls.TryGetValue(id, out var call))
                        calls[id] = call = new Call { Start = now };
                    call.Name = JsonHelper.GetString(update, "title", JsonHelper.GetString(update, "name", call.Name));
                    call.Kind = JsonHelper.GetString(update, "kind", call.Kind);
                    call.Status = JsonHelper.GetString(update, "status", call.Status);
                    var input = Value(update, "rawInput") ?? Value(update, "input");
                    if (input != null) call.Input = input;
                    var output = JsonHelper.GetDict(update, "rawOutput");
                    var error = Value(update, "error") ?? JsonHelper.GetString(output, "error");
                    if (!string.IsNullOrEmpty(error) || JsonHelper.GetBool(output, "isError") ||
                        JsonHelper.GetInt(output, "exitCode") != 0 || call.Status == "failed")
                    {
                        call.Status = "failed";
                        call.Error = error ?? Value(update, "rawOutput") ?? Value(update, "content") ?? call.Error ?? "Tool failed";
                    }
                    if (call.Status != "completed" && call.Status != "failed" && input == null &&
                        !update.ContainsKey("rawOutput") && !update.ContainsKey("content")) return;
                    var reason = Classify(call.Name + " " + call.Kind + " " + call.Input, call.Error != null);
                    Write(now, "tool_call", this, call.Name, call.Kind, call.Input ?? call.Name, call.Error,
                        reason, (long)(now - call.Start).TotalMilliseconds, status: call.Status ?? "pending", toolCallId: id);
                });
            }

            internal void End(string failure)
            {
                Queue(now => Write(now, "turn_end", this, failure: failure,
                    reason: Count >= 6 ? "multi_step_burst" : "", duration: (long)(now - start).TotalMilliseconds));
            }
        }
    }
}
