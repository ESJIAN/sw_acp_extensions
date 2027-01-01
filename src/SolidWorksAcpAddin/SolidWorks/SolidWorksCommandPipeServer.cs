using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks
{
    /// <summary>
    /// Zero-firewall-popup Windows Named Pipe server running inside SLDWORKS.exe (`\\.\pipe\SolidWorksAcpCommandBridge`).
    /// Lets the global `solidworks-acp-ops` skill CLI script execute CAD operations directly on SolidWorks's STA thread in <10ms.
    /// </summary>
    public sealed class SolidWorksCommandPipeServer : IDisposable
    {
        public const string PIPE_NAME = "SolidWorksAcpCommandBridge";

        private readonly SolidWorksOperationsEngine _engine;
        private CancellationTokenSource _cts;

        public SolidWorksCommandPipeServer(SolidWorksOperationsEngine engine)
        {
            _engine = engine;
        }

        public void Start()
        {
            Stop();
            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(token), token);
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(
                        PIPE_NAME,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    var clientPipe = pipe;
                    pipe = null; // Hand off ownership to client handler
                    _ = Task.Run(() => HandleClientConnectionAsync(clientPipe), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    pipe?.Dispose();
                    break;
                }
                catch
                {
                    pipe?.Dispose();
                    await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleClientConnectionAsync(NamedPipeServerStream pipe)
        {
            using (pipe)
            using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true, NewLine = "\n" })
            {
                string reqLine = null, action = "", failure = null;
                var timer = new Stopwatch();
                try
                {
                    reqLine = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(reqLine)) return;
                    timer.Start();

                    var req = JsonHelper.DeserializeObject(reqLine);
                    action = JsonHelper.GetString(req, "action", "");
                    var args = JsonHelper.GetDict(req, "args") ?? req;

                    var result = _engine.Execute(action, args);
                    if (!JsonHelper.GetBool(result, "ok"))
                        failure = JsonHelper.GetString(result, "error", "Operation failed");
                    await writer.WriteLineAsync(JsonHelper.Serialize(result)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                    var err = new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = ex.Message
                    };
                    try { await writer.WriteLineAsync(JsonHelper.Serialize(err)).ConfigureAwait(false); } catch { }
                }
                finally
                {
                    if (timer.IsRunning)
                        UsageTelemetryLogger.Pipe(action, reqLine, failure, timer.ElapsedMilliseconds);
                }
            }
        }

        public void Stop()
        {
            var cts = _cts;
            _cts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
