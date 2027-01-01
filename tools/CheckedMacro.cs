using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using SolidWorksAcpAddin.Acp;
using Args = System.Collections.Generic.Dictionary<string, object>;

namespace SolidWorksAcpCli
{
    internal static class CheckedMacro
    {
        private static readonly Encoding Gbk = Encoding.GetEncoding(936,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        private static string Required(Args args, params string[] keys)
        {
            foreach (var key in keys)
                if (args.TryGetValue(key, out var value) && value is string s && !string.IsNullOrWhiteSpace(s))
                    return s;
            throw new ArgumentException("缺少参数 --" + keys[0]);
        }

        private static string Decode(byte[] bytes, string encoding)
        {
            bool bom = bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191;
            if (encoding == "gbk" && !bom) return Gbk.GetString(bytes);
            try { return bom ? Utf8.GetString(bytes, 3, bytes.Length - 3) : Utf8.GetString(bytes); }
            catch (DecoderFallbackException) when (!bom && encoding == "auto")
            {
                return Gbk.GetString(bytes);
            }
        }

        private static byte[] ConvertSource(byte[] bytes, string encoding)
        {
            if (encoding != "utf8" && encoding != "utf-8" && encoding != "gbk")
                throw new ArgumentException("--encoding 必须是 utf8 或 gbk");
            string text;
            try { text = Decode(bytes, encoding); }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("宏源文件解码失败，请检查 --encoding utf8|gbk", ex);
            }
            if (string.IsNullOrWhiteSpace(text) || text.Contains("\0"))
                throw new InvalidDataException("不支持空宏或二进制宏");
            text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
            try
            {
                var result = Gbk.GetBytes(text);
                if (Gbk.GetString(result) == text) return result;
            }
            catch (EncoderFallbackException ex)
            {
                throw new InvalidDataException("宏无法无损转换为 GBK，字符位置 " + ex.Index, ex);
            }
            throw new InvalidDataException("宏无法无损转换为 GBK");
        }

        internal static Args Run(Args args, Func<string, Args, Args> dispatch)
        {
            var source = Path.GetFullPath(Required(args, "path", "macroPath"));
            var log = Path.GetFullPath(Required(args, "logPath", "log-path", "log"));
            var module = Required(args, "module");
            var entry = Required(args, "procedure", "entry");
            var timeout = JsonHelper.GetString(args, "timeoutMs", JsonHelper.GetString(args, "timeout-ms", "30000"));
            if (!int.TryParse(timeout, out int limit) || limit <= 0) throw new ArgumentException("--timeoutMs 必须为正整数");
            if (source.Equals(log, StringComparison.OrdinalIgnoreCase) || Directory.Exists(log))
                throw new ArgumentException("日志路径必须是独立文件");
            switch (Path.GetExtension(source).ToLowerInvariant())
            {
                case ".swb": case ".bas": case ".txt": break;
                default: throw new ArgumentException("仅接受 .swb/.bas/.txt 文本宏，二进制宏请使用 run_macro");
            }
            using (var input = File.OpenRead(source))
            using (var buffer = new MemoryStream())
            {
                input.CopyTo(buffer);
                var bytes = ConvertSource(buffer.ToArray(), JsonHelper.GetString(args, "encoding", "utf8").ToLowerInvariant());
                Directory.CreateDirectory(Path.GetDirectoryName(log));
                var marker = log + ".pending";
                var id = Guid.NewGuid().ToString("N");
                var copy = Path.Combine(Path.GetTempPath(), "sw-acp-" + id + ".swb");
                var result = new Args { ["action"] = "run_macro_checked", ["ok"] = false, ["logPath"] = log };
                bool pending = false, created = false;
                using (var guard = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    try
                    {
                        using (var output = File.Open(copy, FileMode.CreateNew, FileAccess.Write))
                        {
                            created = true;
                            output.Write(bytes, 0, bytes.Length);
                        }
                        if (File.Exists(log))
                        {
                            var backup = log + "." + id + ".bak";
                            File.Move(log, backup);
                            result["previousLogPath"] = backup;
                        }
                        var request = new Args { ["path"] = copy, ["module"] = module, ["procedure"] = entry };
                        Args reply = null;
                        Exception failure = null;
                        var thread = new Thread(() =>
                        {
                            try { reply = dispatch("run_macro", request); }
                            catch (Exception ex) { failure = ex; }
                        }) { IsBackground = true };
                        thread.SetApartmentState(ApartmentState.STA);
                        var clock = Stopwatch.StartNew();
                        thread.Start();
                        // A timed-out RunMacro2 can still consume the copy and write to the log.
                        pending = !thread.Join(limit);
                        if (pending || failure != null || reply == null || JsonHelper.GetBool(reply, "executionUnknown"))
                        {
                            result["error"] = (pending ? "宏执行等待超时" : failure?.Message ?? JsonHelper.GetString(reply, "error", "无响应"))
                                + "；结果未确认，请勿重试，确认宏结束后清理副本和 .pending 文件";
                            result["timedOut"] = pending;
                            result["copyPath"] = copy;
                            pending = true;
                            return result;
                        }
                        result["macro"] = reply;
                        bool ok = JsonHelper.GetBool(reply, "ok");
                        if (!ok) result["error"] = JsonHelper.GetString(reply, "error", "宏执行失败");
                        do
                        {
                            try
                            {
                                if (File.Exists(log))
                                {
                                    var text = Decode(File.ReadAllBytes(log), "auto");
                                    if (!string.IsNullOrWhiteSpace(text))
                                    {
                                        result["log"] = text;
                                        result["ok"] = ok;
                                        return result;
                                    }
                                }
                            }
                            catch (IOException) { /* writer still holds the file */ }
                            if (!ok) return result;
                            Thread.Sleep(25);
                        } while (clock.ElapsedMilliseconds < limit);
                        result["timedOut"] = true;
                        result["error"] = "等待本轮非空日志超时，宏已返回，请勿自动重试";
                        return result;
                    }
                    catch (Exception ex)
                    {
                        result["error"] = ex.Message;
                        return result;
                    }
                    finally
                    {
                        if (!pending)
                        {
                            guard.Dispose();
                            File.Delete(marker);
                            if (created) File.Delete(copy);
                        }
                    }
                }
            }
        }
    }
}
