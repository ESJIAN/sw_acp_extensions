using System;
using System.IO;
using System.Text;
using System.Threading;
using SolidWorksAcpCli;
using Args = System.Collections.Generic.Dictionary<string, object>;

class CheckedMacroSmoke
{
    static void Assert(bool condition, string label)
    {
        if (!condition) throw new Exception(label);
    }

    static void Main()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var src = Path.Combine(dir.FullName, "source.swb");
        var log = Path.Combine(dir.FullName, "result.log");
        var args = new Args { ["path"] = src, ["module"] = "Example", ["entry"] = "Start", ["logPath"] = log, ["timeoutMs"] = 500 };
        var gbk = Encoding.GetEncoding(936);
        string copy = null;
        int calls = 0;
        try
        {
            File.WriteAllText(src, "中文\nA\rB\r\n", Encoding.UTF8);
            string original = Convert.ToBase64String(File.ReadAllBytes(src));
            File.WriteAllText(log, "stale");
            var response = CheckedMacro.Run(args, (action, request) =>
            {
                calls++;
                copy = (string)request["path"];
                Assert(action == "run_macro" && (string)request["procedure"] == "Start" && (string)request["module"] == "Example", "dispatch");
                Assert(src != copy && gbk.GetString(File.ReadAllBytes(copy)) == "中文\r\nA\r\nB\r\n", "conversion");
                File.AppendAllText(log, "本轮", gbk);
                return new Args { ["ok"] = true };
            });
            Assert((bool)response["ok"] && (string)response["log"] == "本轮" && calls == 1, "fresh log");
            Assert(!File.Exists(copy) && File.ReadAllText((string)response["previousLogPath"]) == "stale", "backup");
            Assert(original == Convert.ToBase64String(File.ReadAllBytes(src)), "source unchanged");
            args["timeoutMs"] = 100;
            response = CheckedMacro.Run(args, (a, b) => new Args { ["ok"] = true });
            Assert(!(bool)response["ok"] && (bool)response["timedOut"] && !response.ContainsKey("log"), "missing log");
            response = CheckedMacro.Run(args, (a, b) => new Args { ["ok"] = false, ["error"] = "failed" });
            Assert(!(bool)response["ok"] && (string)response["error"] == "failed", "macro failure");
            response = CheckedMacro.Run(args, (a, b) => { Thread.Sleep(350); return null; });
            Assert((bool)response["timedOut"] && File.Exists(log + ".pending"), "execution timeout");
            Thread.Sleep(400);
            File.Delete((string)response["copyPath"]);
            File.Delete(log + ".pending");
            File.WriteAllText(src, "🚀");
            try { CheckedMacro.Run(args, (a,b) => { calls++; return null; }); throw new Exception("loss accepted"); }
            catch (InvalidDataException ex) { Assert(ex.Message.Contains("GBK") && calls == 1, "loss rejected"); }
            Console.WriteLine("PASS: checked macro (fake dispatch only)");
        }
        finally { dir.Delete(true); }
    }
}
