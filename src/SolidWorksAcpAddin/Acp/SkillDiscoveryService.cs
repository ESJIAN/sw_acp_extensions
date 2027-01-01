using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SolidWorksAcpAddin.Acp
{
    internal static class SkillDiscoveryService
    {
        private static readonly Dictionary<string, (DateTime expires, object[] skills)> Cache =
            new Dictionary<string, (DateTime, object[])>(StringComparer.OrdinalIgnoreCase);

        public static object[] Discover(string agent, string cwd) => DiscoverCached(agent, cwd, false);

        public static object[] DiscoverCached(string agent, string cwd, bool forceRefresh)
        {
            string key = agent + "\0" + cwd;
            // Scans already run off the STA. Serialize concurrent startup requests.
            lock (Cache)
            {
                if (!forceRefresh && Cache.TryGetValue(key, out var hit) && hit.expires > DateTime.UtcNow)
                    return hit.skills;
                var skills = ScanSkills(agent, cwd);
                if (Cache.Count >= 16) Cache.Clear();
                Cache[key] = (DateTime.UtcNow.AddSeconds(30), skills);
                return skills;
            }
        }

        private static object[] ScanSkills(string agent, string cwd)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var found = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var match = Regex.Match(agent ?? "", @"\b(claude|codex|agy|antigravity|gemini)\b", RegexOptions.IgnoreCase);
            string kind = match.Value.ToLowerInvariant();

            // Lowest priority first. A project copy overrides a user installation.
            void Scan(string root, string relative, string source)
            {
                if (string.IsNullOrWhiteSpace(root)) return;
                try
                {
                    string folder = Path.GetFullPath(Path.Combine(root, relative, "skills"));
                    if (!Directory.Exists(folder)) return;
                    foreach (string dir in Directory.EnumerateDirectories(folder))
                    {
                        string path = Path.Combine(dir, "SKILL.md");
                        try
                        {
                            if (!File.Exists(path)) continue;
                            var meta = ReadMetadata(path);
                            if (meta == null) continue;
                            meta["source"] = source;
                            meta["kind"] = "skill";
                            meta["path"] = path;
                            found[meta["name"]] = meta;
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }

            Scan(home, ".agents", "共享");
            if (kind == "claude" || kind == "codex")
                Scan(home, "." + kind, kind);
            else if (kind != "")
            {
                Scan(home, ".gemini", "Gemini");
                Scan(home, @".gemini\config", "Gemini");
            }
            if (kind != "claude") Scan(cwd, ".agents", "项目");
            if (kind == "claude" || kind == "codex") Scan(cwd, "." + kind, "项目");
            return found.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => k.Value).ToArray();
        }

        private static Dictionary<string, string> ReadMetadata(string path)
        {
            // Bound the read even for a malformed file with no newline or closing delimiter.
            var buffer = new char[32768];
            string header;
            using (var reader = File.OpenText(path))
                header = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
            using (var lines = new StringReader(header))
            {
                if (lines.ReadLine()?.Trim() != "---") return null;
                var fields = new Dictionary<string, string>();
                string key = null, line;
                while ((line = lines.ReadLine()) != null && line.TrimEnd() != "---")
                {
                    if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#")) continue;
                    if (char.IsWhiteSpace(line[0]))
                    {
                        if (key == "description") fields[key] += " " + line.Trim();
                        continue;
                    }
                    int colon = line.IndexOf(':');
                    key = colon > 0 ? line.Substring(0, colon).Trim() : null;
                    if (key != "name" && key != "description") continue;
                    string value = line.Substring(colon + 1).Trim();
                    fields[key] = Regex.IsMatch(value, @"^[>|][-+]?$") ? "" : value;
                }
                if (line == null) return null;
                foreach (string field in new[] { "name", "description" })
                {
                    string value = fields.TryGetValue(field, out var raw) ? raw.Trim() : "";
                    if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[0] == value[value.Length - 1])
                        value = value.Substring(1, value.Length - 2).Trim();
                    if (field == "name" && (value.Length == 0 || value.Length > 128)) return null;
                    fields[field] = value.Length > 320 ? value.Substring(0, char.IsHighSurrogate(value[319]) ? 319 : 320).TrimEnd() + "…" : value;
                }
                return fields;
            }
        }
    }
}
