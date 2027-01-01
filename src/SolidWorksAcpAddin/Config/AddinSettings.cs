using System;
using System.Collections;
using System.Collections.Generic;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.Config
{
    public class AgentProfile
    {
        public string id { get; set; }
        public string name { get; set; }
        public string command { get; set; }
        public string args { get; set; }
        public Dictionary<string, string> env { get; set; } = new Dictionary<string, string>();
    }

    public class AddinSettings
    {
        public string activeProfileId { get; set; } = "antigravity-cli";
        public string lastConnectedProfileId { get; set; } = "";
        public bool autoConnectLastCli { get; set; } = true;
        public string activeConversationId { get; set; } = "";
        public bool autoSwitchSessionByPart { get; set; } = true;
        public bool showTabNumbers { get; set; } = false;
        public string themeMode { get; set; } = "dark";
        public string preferredModelValue { get; set; } = "";
        public string preferredThoughtLevel { get; set; } = "";
        public string preferredModeId { get; set; } = "";
        public string busySendMode { get; set; } = "queue";
        public string workingDirectory { get; set; } = "";
        public bool autoSyncSelection { get; set; } = true;
        public bool allowClientFsAccess { get; set; } = true;
        public bool autoApprovePermissions { get; set; } = true;
        public string mcpServersJson { get; set; } = "{\n  \"mcpServers\": {}\n}";
        public List<AgentProfile> profiles { get; set; } = new List<AgentProfile>();

        private static string SettingsFilePath =>
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SolidWorksAcpAddin",
                "settings.json");

        public static AddinSettings LoadOrDefault()
        {
            try
            {
                if (System.IO.File.Exists(SettingsFilePath))
                {
                    string raw = System.IO.File.ReadAllText(SettingsFilePath, System.Text.Encoding.UTF8);
                    var dict = JsonHelper.DeserializeObject(raw);
                    if (dict != null)
                    {
                        var loaded = FromDictionary(dict);
                        var defaults = CreateDefaultProfiles();
                        if (loaded.profiles == null || loaded.profiles.Count == 0)
                        {
                            loaded.profiles = defaults;
                        }
                        else
                        {
                            // Merge any newly added built-in presets (e.g. antigravity-cli) into existing saved settings
                            var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var ep in loaded.profiles)
                            {
                                if (!string.IsNullOrEmpty(ep.id)) existingIds.Add(ep.id);
                            }
                            int insertIdx = 0;
                            foreach (var dp in defaults)
                            {
                                if (!existingIds.Contains(dp.id))
                                {
                                    loaded.profiles.Insert(insertIdx++, dp);
                                }
                            }
                        }
                        return loaded;
                    }
                }
            }
            catch
            {
                // Fall back to defaults if corrupted
            }

            return new AddinSettings
            {
                activeProfileId = "antigravity-cli",
                lastConnectedProfileId = "antigravity-cli",
                autoConnectLastCli = true,
                activeConversationId = "",
                autoSwitchSessionByPart = true,
                showTabNumbers = false,
                themeMode = "dark",
                busySendMode = "queue",
                workingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                autoSyncSelection = true,
                allowClientFsAccess = true,
                autoApprovePermissions = true,
                mcpServersJson = "{\n  \"mcpServers\": {}\n}",
                profiles = CreateDefaultProfiles()
            };
        }

        public void Save()
        {
            string dir = System.IO.Path.GetDirectoryName(SettingsFilePath);
            if (!System.IO.Directory.Exists(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
            string json = JsonHelper.Serialize(ToDictionary());
            System.IO.File.WriteAllText(SettingsFilePath, json, new System.Text.UTF8Encoding(false));
        }

        public Dictionary<string, object> ToDictionary()
        {
            var profileList = new List<Dictionary<string, object>>();
            foreach (var p in profiles ?? new List<AgentProfile>())
            {
                profileList.Add(new Dictionary<string, object>
                {
                    ["id"] = p.id ?? Guid.NewGuid().ToString("N"),
                    ["name"] = p.name ?? "Custom Agent",
                    ["command"] = p.command ?? "",
                    ["args"] = p.args ?? "",
                    ["env"] = p.env ?? new Dictionary<string, string>()
                });
            }

            return new Dictionary<string, object>
            {
                ["activeProfileId"] = activeProfileId ?? "antigravity-cli",
                ["lastConnectedProfileId"] = lastConnectedProfileId ?? "",
                ["autoConnectLastCli"] = autoConnectLastCli,
                ["activeConversationId"] = activeConversationId ?? "",
                ["autoSwitchSessionByPart"] = autoSwitchSessionByPart,
                ["showTabNumbers"] = showTabNumbers,
                ["themeMode"] = string.IsNullOrWhiteSpace(themeMode) ? "dark" : themeMode,
                ["preferredModelValue"] = preferredModelValue ?? "",
                ["preferredThoughtLevel"] = preferredThoughtLevel ?? "",
                ["preferredModeId"] = preferredModeId ?? "",
                ["busySendMode"] = NormalizeBusySendMode(busySendMode),
                ["workingDirectory"] = workingDirectory ?? "",
                ["autoSyncSelection"] = autoSyncSelection,
                ["allowClientFsAccess"] = allowClientFsAccess,
                ["autoApprovePermissions"] = autoApprovePermissions,
                ["mcpServersJson"] = mcpServersJson ?? "{\n  \"mcpServers\": {}\n}",
                ["profiles"] = profileList
            };
        }

        public static AddinSettings FromDictionary(IDictionary<string, object> dict)
        {
            var s = new AddinSettings
            {
                activeProfileId = JsonHelper.GetString(dict, "activeProfileId", "antigravity-cli"),
                lastConnectedProfileId = JsonHelper.GetString(dict, "lastConnectedProfileId", ""),
                autoConnectLastCli = JsonHelper.GetBool(dict, "autoConnectLastCli", true),
                activeConversationId = JsonHelper.GetString(dict, "activeConversationId", ""),
                autoSwitchSessionByPart = JsonHelper.GetBool(dict, "autoSwitchSessionByPart", true),
                showTabNumbers = JsonHelper.GetBool(dict, "showTabNumbers", false),
                themeMode = JsonHelper.GetString(dict, "themeMode", "dark"),
                preferredModelValue = JsonHelper.GetString(dict, "preferredModelValue", ""),
                preferredThoughtLevel = JsonHelper.GetString(dict, "preferredThoughtLevel", ""),
                preferredModeId = JsonHelper.GetString(dict, "preferredModeId", ""),
                busySendMode = NormalizeBusySendMode(JsonHelper.GetString(dict, "busySendMode", "queue")),
                workingDirectory = JsonHelper.GetString(dict, "workingDirectory", ""),
                autoSyncSelection = JsonHelper.GetBool(dict, "autoSyncSelection", true),
                allowClientFsAccess = JsonHelper.GetBool(dict, "allowClientFsAccess", true),
                autoApprovePermissions = JsonHelper.GetBool(dict, "autoApprovePermissions", true),
                mcpServersJson = JsonHelper.GetString(dict, "mcpServersJson", "{\n  \"mcpServers\": {}\n}"),
                profiles = new List<AgentProfile>()
            };

            var rawProfiles = JsonHelper.GetList(dict, "profiles");
            if (rawProfiles != null)
            {
                foreach (object item in rawProfiles)
                {
                    if (item is IDictionary<string, object> pDict)
                    {
                        var envMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        var rawEnv = JsonHelper.GetDict(pDict, "env");
                        if (rawEnv != null)
                        {
                            foreach (var kv in rawEnv)
                            {
                                envMap[kv.Key] = Convert.ToString(kv.Value ?? "");
                            }
                        }

                        s.profiles.Add(new AgentProfile
                        {
                            id = JsonHelper.GetString(pDict, "id", Guid.NewGuid().ToString("N")),
                            name = JsonHelper.GetString(pDict, "name", "CLI Agent"),
                            command = JsonHelper.GetString(pDict, "command", ""),
                            args = JsonHelper.GetString(pDict, "args", ""),
                            env = envMap
                        });
                    }
                }
            }

            return s;
        }

        public static string NormalizeBusySendMode(string mode)
        {
            return string.Equals(mode, "interrupt", StringComparison.OrdinalIgnoreCase)
                ? "interrupt"
                : "queue";
        }

        public string GetPreferredAutoConnectProfileId()
        {
            if (!string.IsNullOrWhiteSpace(lastConnectedProfileId) && profiles != null)
            {
                foreach (var p in profiles)
                {
                    if (string.Equals(p.id, lastConnectedProfileId, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(p.command))
                    {
                        return p.id;
                    }
                }
            }
            return GetActiveProfile()?.id ?? "antigravity-cli";
        }

        public AgentProfile GetActiveProfile()
        {
            if (profiles == null || profiles.Count == 0)
            {
                profiles = CreateDefaultProfiles();
            }
            foreach (var p in profiles)
            {
                if (string.Equals(p.id, activeProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    return p;
                }
            }
            return profiles[0];
        }

        public static List<AgentProfile> CreateDefaultProfiles()
        {
            return new List<AgentProfile>
            {
                new AgentProfile
                {
                    id = "antigravity-cli",
                    name = "Antigravity CLI (agy acp · 本机已检测)",
                    command = "agy",
                    args = "acp --dangerously-skip-permissions"
                },
                new AgentProfile
                {
                    id = "codebuddy",
                    name = "CodeBuddy ACP (本机已检测)",
                    command = "codebuddy-acp-server",
                    args = ""
                },
                new AgentProfile
                {
                    id = "codex-acp",
                    name = "Codex CLI (via @zed-industries/codex-acp)",
                    command = "npx",
                    args = "-y @zed-industries/codex-acp"
                },
                new AgentProfile
                {
                    id = "claude-code-acp",
                    name = "Claude Code (via @zed-industries/claude-code-acp)",
                    command = "npx",
                    args = "-y @zed-industries/claude-code-acp"
                },
                new AgentProfile
                {
                    id = "gemini-cli",
                    name = "Gemini CLI (--experimental-acp)",
                    command = "gemini",
                    args = "--experimental-acp"
                },
                new AgentProfile
                {
                    id = "opencode",
                    name = "OpenCode CLI (opencode acp)",
                    command = "opencode",
                    args = "acp"
                },
                new AgentProfile
                {
                    id = "custom",
                    name = "自定义外部 ACP CLI",
                    command = "",
                    args = ""
                }
            };
        }

        /// <summary>
        /// Normalizes either Claude Desktop / Cursor MCP config format:
        ///   { "mcpServers": { "sw-mcp": { "command": "python", "args": ["server.py"], "env": {"K":"V"} } } }
        /// OR direct map format:
        ///   { "sw-mcp": { "command": "...", "args": [...] } }
        /// OR ACP native array format:
        ///   [ { "name": "sw-mcp", "command": "...", "args": [...], "env": [{"name":"K","value":"V"}] } ]
        /// into an ACP-compliant McpServer list for `session/new`.
        /// </summary>
        public static List<Dictionary<string, object>> ParseAcpMcpServers(string json)
        {
            var result = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            object parsed = JsonHelper.DeserializeAny(json);
            if (parsed == null)
            {
                return result;
            }

            var list = JsonHelper.ToObjectList(parsed);
            if (list != null)
            {
                foreach (object item in list)
                {
                    if (item is IDictionary<string, object> entry)
                    {
                        var normalized = NormalizeSingleMcpEntry(JsonHelper.GetString(entry, "name", "mcp-server"), entry);
                        if (normalized != null) result.Add(normalized);
                    }
                }
                return result;
            }

            if (parsed is IDictionary<string, object> rootObj)
            {
                IDictionary<string, object> serversMap = rootObj;
                if (rootObj.ContainsKey("mcpServers"))
                {
                    var innerList = JsonHelper.GetList(rootObj, "mcpServers");
                    if (innerList != null)
                    {
                        foreach (object item in innerList)
                        {
                            if (item is IDictionary<string, object> entry)
                            {
                                var normalized = NormalizeSingleMcpEntry(JsonHelper.GetString(entry, "name", "mcp-server"), entry);
                                if (normalized != null) result.Add(normalized);
                            }
                        }
                        return result;
                    }

                    var innerDict = JsonHelper.GetDict(rootObj, "mcpServers");
                    if (innerDict != null)
                    {
                        serversMap = innerDict;
                    }
                }

                foreach (var kv in serversMap)
                {
                    if (kv.Value is IDictionary<string, object> serverCfg)
                    {
                        var normalized = NormalizeSingleMcpEntry(kv.Key, serverCfg);
                        if (normalized != null) result.Add(normalized);
                    }
                }
            }

            return result;
        }

        private static Dictionary<string, object> NormalizeSingleMcpEntry(string fallbackName, IDictionary<string, object> cfg)
        {
            if (cfg == null) return null;
            if (JsonHelper.GetBool(cfg, "disabled", false)) return null;

            string name = JsonHelper.GetString(cfg, "name", fallbackName) ?? fallbackName;
            string url = JsonHelper.GetString(cfg, "url", null);
            string type = JsonHelper.GetString(cfg, "type", null);

            if (!string.IsNullOrWhiteSpace(url))
            {
                string transport = string.Equals(type, "sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "http";
                var headersList = new List<Dictionary<string, object>>();
                var rawHeadersList = JsonHelper.GetList(cfg, "headers");
                if (rawHeadersList != null)
                {
                    foreach (object h in rawHeadersList)
                    {
                        if (h is IDictionary<string, object> hd)
                        {
                            headersList.Add(new Dictionary<string, object>
                            {
                                ["name"] = JsonHelper.GetString(hd, "name", ""),
                                ["value"] = JsonHelper.GetString(hd, "value", "")
                            });
                        }
                    }
                }
                else
                {
                    var rawHeadersDict = JsonHelper.GetDict(cfg, "headers");
                    if (rawHeadersDict != null)
                    {
                        foreach (var hk in rawHeadersDict)
                        {
                            headersList.Add(new Dictionary<string, object>
                            {
                                ["name"] = hk.Key,
                                ["value"] = Convert.ToString(hk.Value ?? "")
                            });
                        }
                    }
                }

                return new Dictionary<string, object>
                {
                    ["type"] = transport,
                    ["name"] = name,
                    ["url"] = url,
                    ["headers"] = headersList
                };
            }

            string command = JsonHelper.GetString(cfg, "command", null);
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            var argsList = new List<string>();
            var rawArgs = JsonHelper.GetList(cfg, "args");
            if (rawArgs != null)
            {
                foreach (object a in rawArgs)
                {
                    if (a != null) argsList.Add(Convert.ToString(a));
                }
            }

            var envList = new List<Dictionary<string, object>>();
            var rawEnvList = JsonHelper.GetList(cfg, "env");
            if (rawEnvList != null)
            {
                foreach (object e in rawEnvList)
                {
                    if (e is IDictionary<string, object> ed)
                    {
                        string envName = JsonHelper.GetString(ed, "name", "");
                        if (!string.IsNullOrEmpty(envName))
                        {
                            envList.Add(new Dictionary<string, object>
                            {
                                ["name"] = envName,
                                ["value"] = JsonHelper.GetString(ed, "value", "")
                            });
                        }
                    }
                }
            }
            else
            {
                var rawEnvDict = JsonHelper.GetDict(cfg, "env");
                if (rawEnvDict != null)
                {
                    foreach (var ek in rawEnvDict)
                    {
                        envList.Add(new Dictionary<string, object>
                        {
                            ["name"] = ek.Key,
                            ["value"] = Convert.ToString(ek.Value ?? "")
                        });
                    }
                }
            }

            return new Dictionary<string, object>
            {
                ["name"] = name,
                ["command"] = command,
                ["args"] = argsList,
                ["env"] = envList
            };
        }
    }
}
