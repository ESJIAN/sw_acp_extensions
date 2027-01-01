using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.Config
{
    /// <summary>
    /// Represents a Tab Group (`会话组`) that organizes multiple conversations belonging to a SolidWorks Part/Assembly.
    /// Memory is delegated natively to the underlying CLI Agent Harness; this group strictly manages UI session orchestration.
    /// </summary>
    public class SessionTabGroup
    {
        public string id { get; set; }
        public string name { get; set; } = "Group";
        public string color { get; set; } = "#22c55e";
        public bool collapsed { get; set; }
        public string documentTitle { get; set; } = "";
        public string documentPath { get; set; } = "";
        public string createdAt { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                ["id"] = id ?? ("grp_" + Guid.NewGuid().ToString("N").Substring(0, 8)),
                ["name"] = string.IsNullOrWhiteSpace(name) ? "Group" : name,
                ["color"] = string.IsNullOrWhiteSpace(color) ? "#22c55e" : color,
                ["collapsed"] = collapsed,
                ["documentTitle"] = documentTitle ?? "",
                ["documentPath"] = documentPath ?? "",
                ["createdAt"] = createdAt ?? DateTime.Now.ToString("o")
            };
        }

        public static SessionTabGroup FromDictionary(IDictionary<string, object> d)
        {
            if (d == null) return null;
            return new SessionTabGroup
            {
                id = JsonHelper.GetString(d, "id", "grp_" + Guid.NewGuid().ToString("N").Substring(0, 8)),
                name = JsonHelper.GetString(d, "name", "Group"),
                color = JsonHelper.GetString(d, "color", "#22c55e"),
                collapsed = JsonHelper.GetBool(d, "collapsed", false),
                documentTitle = JsonHelper.GetString(d, "documentTitle", ""),
                documentPath = JsonHelper.GetString(d, "documentPath", ""),
                createdAt = JsonHelper.GetString(d, "createdAt", DateTime.Now.ToString("o"))
            };
        }
    }

    public class ConversationMeta
    {
        public string id { get; set; }
        public string title { get; set; } = "New Chat";
        public string groupId { get; set; } = "";
        public bool tabOpen { get; set; } = true;
        public string profileId { get; set; } = "antigravity-cli";
        public string agentName { get; set; } = "";
        public string acpSessionId { get; set; } = "";
        public string cwd { get; set; } = "";
        public string documentTitle { get; set; } = "";
        public string documentPath { get; set; } = "";
        public bool pinned { get; set; }
        public int turnCount { get; set; }
        public string preview { get; set; } = "";
        public string createdAt { get; set; }
        public string updatedAt { get; set; }

        public Dictionary<string, object> ToMetaDictionary()
        {
            return new Dictionary<string, object>
            {
                ["id"] = id ?? "",
                ["title"] = string.IsNullOrWhiteSpace(title) ? "New Chat" : title,
                ["groupId"] = groupId ?? "",
                ["tabOpen"] = tabOpen,
                ["profileId"] = profileId ?? "",
                ["agentName"] = agentName ?? "",
                ["acpSessionId"] = acpSessionId ?? "",
                ["cwd"] = cwd ?? "",
                ["documentTitle"] = documentTitle ?? "",
                ["documentPath"] = documentPath ?? "",
                ["pinned"] = pinned,
                ["turnCount"] = turnCount,
                ["preview"] = preview ?? "",
                ["createdAt"] = createdAt ?? DateTime.Now.ToString("o"),
                ["updatedAt"] = updatedAt ?? DateTime.Now.ToString("o")
            };
        }

        public static ConversationMeta FromDictionary(IDictionary<string, object> d)
        {
            if (d == null) return null;
            string rawGrp = JsonHelper.GetString(d, "groupId", "");
            if (string.Equals(rawGrp, "default", StringComparison.OrdinalIgnoreCase)) rawGrp = "";

            return new ConversationMeta
            {
                id = JsonHelper.GetString(d, "id", ""),
                title = JsonHelper.GetString(d, "title", "New Chat"),
                groupId = rawGrp ?? "",
                tabOpen = JsonHelper.GetBool(d, "tabOpen", true),
                profileId = JsonHelper.GetString(d, "profileId", "antigravity-cli"),
                agentName = JsonHelper.GetString(d, "agentName", ""),
                acpSessionId = JsonHelper.GetString(d, "acpSessionId", ""),
                cwd = JsonHelper.GetString(d, "cwd", ""),
                documentTitle = JsonHelper.GetString(d, "documentTitle", ""),
                documentPath = JsonHelper.GetString(d, "documentPath", ""),
                pinned = JsonHelper.GetBool(d, "pinned", false),
                turnCount = JsonHelper.GetInt(d, "turnCount", 0),
                preview = JsonHelper.GetString(d, "preview", ""),
                createdAt = JsonHelper.GetString(d, "createdAt", DateTime.Now.ToString("o")),
                updatedAt = JsonHelper.GetString(d, "updatedAt", DateTime.Now.ToString("o"))
            };
        }
    }

    /// <summary>
    /// Thread-safe local persistence engine for Per-Part Conversation History and Session Tab Groups (`会话组`).
    /// </summary>
    public sealed class SessionMemoryStore
    {
        private readonly object _sync = new object();
        private readonly string _baseDir;
        private readonly string _convDir;
        private readonly string _groupsFile;
        private readonly string _indexFile;

        private List<SessionTabGroup> _groups = new List<SessionTabGroup>();
        private List<ConversationMeta> _conversations = new List<ConversationMeta>();

        public string AttachmentDirectory => Path.Combine(_baseDir, "attachments");

        public SessionMemoryStore(string customBaseDir = null)
        {
            _baseDir = string.IsNullOrWhiteSpace(customBaseDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SolidWorksAcpAddin")
                : customBaseDir;
            _convDir = Path.Combine(_baseDir, "conversations");
            _groupsFile = Path.Combine(_baseDir, "session_groups.json");
            _indexFile = Path.Combine(_baseDir, "conversations_index.json");

            Directory.CreateDirectory(_baseDir);
            Directory.CreateDirectory(_convDir);
            LoadAllFromDisk();
        }

        private void LoadAllFromDisk()
        {
            lock (_sync)
            {
                _groups = new List<SessionTabGroup>();
                if (File.Exists(_groupsFile))
                {
                    try
                    {
                        var root = JsonHelper.DeserializeObject(File.ReadAllText(_groupsFile, Encoding.UTF8));
                        var list = JsonHelper.GetList(root, "groups");
                        if (list != null)
                        {
                            foreach (object item in list)
                            {
                                if (item is IDictionary<string, object> gd)
                                {
                                    var grp = SessionTabGroup.FromDictionary(gd);
                                    if (grp != null && !string.IsNullOrWhiteSpace(grp.id) &&
                                        !string.Equals(grp.id, "default", StringComparison.OrdinalIgnoreCase))
                                    {
                                        _groups.Add(grp);
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }

                _conversations = new List<ConversationMeta>();
                if (File.Exists(_indexFile))
                {
                    try
                    {
                        var root = JsonHelper.DeserializeObject(File.ReadAllText(_indexFile, Encoding.UTF8));
                        var list = JsonHelper.GetList(root, "conversations");
                        if (list != null)
                        {
                            foreach (object item in list)
                            {
                                if (item is IDictionary<string, object> cd)
                                {
                                    var meta = ConversationMeta.FromDictionary(cd);
                                    if (meta != null && !string.IsNullOrWhiteSpace(meta.id))
                                    {
                                        _conversations.Add(meta);
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }

                SortConversationsLocked();
            }
        }

        private void SortConversationsLocked()
        {
            _conversations.Sort((a, b) =>
            {
                if (a.pinned != b.pinned) return a.pinned ? -1 : 1;
                return string.Compare(b.updatedAt ?? "", a.updatedAt ?? "", StringComparison.Ordinal);
            });
        }

        private void SaveGroupsLocked()
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var g in _groups) list.Add(g.ToDictionary());
            string json = JsonHelper.Serialize(new Dictionary<string, object> { ["groups"] = list });
            File.WriteAllText(_groupsFile, json, new UTF8Encoding(false));
        }

        private void SaveIndexLocked()
        {
            SortConversationsLocked();
            var list = new List<Dictionary<string, object>>();
            foreach (var c in _conversations) list.Add(c.ToMetaDictionary());
            string json = JsonHelper.Serialize(new Dictionary<string, object> { ["conversations"] = list });
            File.WriteAllText(_indexFile, json, new UTF8Encoding(false));
        }

        private string GetConversationFilePath(string convId)
        {
            return Path.Combine(_convDir, SanitizeId(convId) + ".json");
        }

        private static string SanitizeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "conv_invalid";
            var sb = new StringBuilder(id.Length);
            foreach (char ch in id)
            {
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-') sb.Append(ch);
            }
            return sb.Length > 0 ? sb.ToString() : "conv_invalid";
        }

        public Dictionary<string, object> GetStateSummary()
        {
            lock (_sync)
            {
                SortConversationsLocked();

                var grpList = new List<Dictionary<string, object>>();
                foreach (var g in _groups) grpList.Add(g.ToDictionary());

                var convList = new List<Dictionary<string, object>>();
                foreach (var c in _conversations) convList.Add(c.ToMetaDictionary());

                return new Dictionary<string, object>
                {
                    ["groups"] = grpList,
                    ["conversations"] = convList
                };
            }
        }

        public ConversationMeta GetConversationMeta(string convId)
        {
            lock (_sync)
            {
                if (string.IsNullOrWhiteSpace(convId)) return null;
                foreach (var c in _conversations)
                {
                    if (string.Equals(c.id, convId, StringComparison.OrdinalIgnoreCase))
                    {
                        return c;
                    }
                }
                return null;
            }
        }

        public Dictionary<string, object> EnsureInitialOrLoadConversation(
            string preferredConvId,
            string profileId,
            string docTitle,
            string docPath,
            string cwd)
        {
            lock (_sync)
            {
                if (!string.IsNullOrWhiteSpace(preferredConvId))
                {
                    var loaded = LoadConversationInternalLocked(preferredConvId, reopenTab: true);
                    if (loaded != null)
                    {
                        if (!string.IsNullOrWhiteSpace(docPath) || !string.IsNullOrWhiteSpace(docTitle))
                        {
                            string loadedDocPath = JsonHelper.GetString(loaded, "documentPath", "");
                            string loadedDocTitle = JsonHelper.GetString(loaded, "documentTitle", "");
                            if (IsSameDocumentScope(loadedDocPath, loadedDocTitle, docPath, docTitle))
                            {
                                return loaded;
                            }
                            var forOpenDoc = FindLatestForDocumentLocked(docPath, docTitle, requireOpenTab: true)
                                             ?? FindLatestForDocumentLocked(docPath, docTitle, requireOpenTab: false);
                            if (forOpenDoc != null)
                            {
                                var docLoaded = LoadConversationInternalLocked(forOpenDoc.id, reopenTab: true);
                                if (docLoaded != null) return docLoaded;
                            }
                        }
                        else
                        {
                            return loaded;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(docPath) || !string.IsNullOrWhiteSpace(docTitle))
                {
                    var byDoc = FindLatestForDocumentLocked(docPath, docTitle, requireOpenTab: true)
                                ?? FindLatestForDocumentLocked(docPath, docTitle, requireOpenTab: false);
                    if (byDoc != null)
                    {
                        var docLoaded = LoadConversationInternalLocked(byDoc.id, reopenTab: true);
                        if (docLoaded != null) return docLoaded;
                    }
                    return CreateConversationInternalLocked("", profileId, docTitle, docPath, cwd);
                }

                if (_conversations.Count > 0)
                {
                    var latest = LoadConversationInternalLocked(_conversations[0].id, reopenTab: true);
                    if (latest != null) return latest;
                }

                return CreateConversationInternalLocked("", profileId, docTitle, docPath, cwd);
            }
        }

        public Dictionary<string, object> GetOrCreateConversationForDocument(
            string docPath,
            string docTitle,
            string profileId,
            string cwd)
        {
            lock (_sync)
            {
                SortConversationsLocked();

                // Clean up abandoned 0-turn ungrouped blank conversations from OTHER documents
                _conversations.RemoveAll(c =>
                {
                    if (c.turnCount == 0 && !c.pinned && string.IsNullOrEmpty(c.groupId) && string.IsNullOrEmpty(c.preview) &&
                        !IsSameDocumentScope(c.documentPath, c.documentTitle, docPath, docTitle))
                    {
                        string f = GetConversationFilePath(c.id);
                        try { if (File.Exists(f)) File.Delete(f); } catch { }
                        return true;
                    }
                    return false;
                });

                var existing = FindLatestForDocumentLocked(docPath, docTitle, requireOpenTab: true)
                               ?? FindLatestForDocumentLocked(docPath, docTitle, requireOpenTab: false);
                if (existing != null)
                {
                    existing.tabOpen = true;
                    SaveIndexLocked();
                    var loaded = LoadConversationInternalLocked(existing.id, reopenTab: true);
                    if (loaded != null) return loaded;
                }

                return CreateConversationInternalLocked("", profileId, docTitle, docPath, cwd);
            }
        }

        private ConversationMeta FindLatestForDocumentLocked(string docPath, string docTitle, bool requireOpenTab)
        {
            SortConversationsLocked();
            foreach (var c in _conversations)
            {
                if (requireOpenTab && !c.tabOpen) continue;
                if (IsSameDocumentScope(c.documentPath, c.documentTitle, docPath, docTitle))
                {
                    return c;
                }
            }
            return null;
        }

        public static bool IsSameDocumentScope(string pathA, string titleA, string pathB, string titleB)
        {
            string cleanPathA = (pathA ?? "").Trim();
            string cleanPathB = (pathB ?? "").Trim();
            if (!string.IsNullOrEmpty(cleanPathA) && !string.IsNullOrEmpty(cleanPathB))
            {
                return string.Equals(cleanPathA, cleanPathB, StringComparison.OrdinalIgnoreCase);
            }

            string cleanTitleA = NormalizeDocTitle(titleA, cleanPathA);
            string cleanTitleB = NormalizeDocTitle(titleB, cleanPathB);
            if (!string.IsNullOrEmpty(cleanTitleA) && !string.IsNullOrEmpty(cleanTitleB))
            {
                return string.Equals(cleanTitleA, cleanTitleB, StringComparison.OrdinalIgnoreCase);
            }

            return string.IsNullOrEmpty(cleanPathA) && string.IsNullOrEmpty(cleanPathB) &&
                   string.IsNullOrEmpty(cleanTitleA) && string.IsNullOrEmpty(cleanTitleB);
        }

        private static string NormalizeDocTitle(string title, string fallbackPath)
        {
            string t = (title ?? "").Trim();
            if (string.IsNullOrEmpty(t) && !string.IsNullOrEmpty(fallbackPath))
            {
                t = Path.GetFileName(fallbackPath);
            }
            return t;
        }

        public Dictionary<string, object> CreateConversation(
            string groupId,
            string profileId,
            string docTitle,
            string docPath,
            string cwd)
        {
            lock (_sync)
            {
                return CreateConversationInternalLocked(groupId, profileId, docTitle, docPath, cwd);
            }
        }

        private Dictionary<string, object> CreateConversationInternalLocked(
            string groupId,
            string profileId,
            string docTitle,
            string docPath,
            string cwd)
        {
            string validGroupId = "";
            if (!string.IsNullOrWhiteSpace(groupId))
            {
                foreach (var g in _groups)
                {
                    if (string.Equals(g.id, groupId, StringComparison.OrdinalIgnoreCase))
                    {
                        validGroupId = g.id;
                        g.collapsed = false;
                        SaveGroupsLocked();
                        break;
                    }
                }
            }

            string now = DateTime.Now.ToString("o");
            string newId = "conv_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);

            var meta = new ConversationMeta
            {
                id = newId,
                title = "New Chat",
                groupId = validGroupId,
                tabOpen = true,
                profileId = string.IsNullOrWhiteSpace(profileId) ? "antigravity-cli" : profileId,
                agentName = "",
                acpSessionId = "",
                cwd = cwd ?? "",
                documentTitle = docTitle ?? "",
                documentPath = docPath ?? "",
                pinned = false,
                turnCount = 0,
                preview = "",
                createdAt = now,
                updatedAt = now
            };

            _conversations.Insert(0, meta);
            SaveIndexLocked();

            var detail = meta.ToMetaDictionary();
            detail["entries"] = new List<object>();
            File.WriteAllText(GetConversationFilePath(newId), JsonHelper.Serialize(detail), new UTF8Encoding(false));
            return detail;
        }

        public Dictionary<string, object> LoadConversation(string convId)
        {
            lock (_sync)
            {
                return LoadConversationInternalLocked(convId, reopenTab: true);
            }
        }

        private Dictionary<string, object> LoadConversationInternalLocked(string convId, bool reopenTab)
        {
            if (string.IsNullOrWhiteSpace(convId)) return null;
            ConversationMeta meta = null;
            foreach (var c in _conversations)
            {
                if (string.Equals(c.id, convId, StringComparison.OrdinalIgnoreCase))
                {
                    meta = c;
                    break;
                }
            }

            if (meta != null && reopenTab && !meta.tabOpen)
            {
                meta.tabOpen = true;
                SaveIndexLocked();
            }

            string file = GetConversationFilePath(convId);
            if (File.Exists(file))
            {
                try
                {
                    var dict = JsonHelper.DeserializeObject(File.ReadAllText(file, Encoding.UTF8));
                    if (dict != null)
                    {
                        if (meta != null)
                        {
                            dict["title"] = meta.title;
                            dict["groupId"] = meta.groupId;
                            dict["tabOpen"] = meta.tabOpen;
                            dict["pinned"] = meta.pinned;
                            if (!string.IsNullOrEmpty(meta.acpSessionId)) dict["acpSessionId"] = meta.acpSessionId;
                        }
                        if (!dict.ContainsKey("entries") || dict["entries"] == null)
                        {
                            dict["entries"] = new List<object>();
                        }
                        return dict;
                    }
                }
                catch { }
            }

            if (meta != null)
            {
                var fallback = meta.ToMetaDictionary();
                fallback["entries"] = new List<object>();
                return fallback;
            }

            return null;
        }

        public Dictionary<string, object> SaveConversationSnapshot(IDictionary<string, object> snapshot)
        {
            if (snapshot == null) return null;
            lock (_sync)
            {
                string id = JsonHelper.GetString(snapshot, "id", "");
                if (string.IsNullOrWhiteSpace(id)) return null;

                ConversationMeta meta = null;
                foreach (var c in _conversations)
                {
                    if (string.Equals(c.id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        meta = c;
                        break;
                    }
                }

                string now = DateTime.Now.ToString("o");
                if (meta == null)
                {
                    meta = ConversationMeta.FromDictionary(snapshot);
                    meta.id = id;
                    meta.createdAt = now;
                    _conversations.Insert(0, meta);
                }

                var entries = JsonHelper.GetList(snapshot, "entries") ?? new List<object>();

                string incomingTitle = JsonHelper.GetString(snapshot, "title", null);
                if (!string.IsNullOrWhiteSpace(incomingTitle) && incomingTitle != "新会话" && incomingTitle != "New Chat")
                {
                    meta.title = incomingTitle;
                }

                int userTurns = 0;
                string firstUserText = null;
                string latestPreview = "";

                foreach (object raw in entries)
                {
                    if (raw is IDictionary<string, object> eDict)
                    {
                        string kind = JsonHelper.GetString(eDict, "kind", "");
                        string txt = (JsonHelper.GetString(eDict, "text", "") ?? "").Trim();
                        if (kind == "user")
                        {
                            userTurns++;
                            if (firstUserText == null && !string.IsNullOrEmpty(txt))
                            {
                                firstUserText = txt;
                            }
                            if (!string.IsNullOrEmpty(txt))
                            {
                                latestPreview = CompactSingleLine(txt, 64);
                            }
                        }
                        else if (kind == "assistant" && !string.IsNullOrEmpty(txt))
                        {
                            latestPreview = CompactSingleLine(txt, 64);
                        }
                    }
                }

                if ((string.IsNullOrWhiteSpace(meta.title) || meta.title == "新会话" || meta.title == "New Chat") &&
                    !string.IsNullOrEmpty(firstUserText))
                {
                    meta.title = CompactSingleLine(firstUserText, 32);
                }

                if (snapshot.ContainsKey("groupId"))
                {
                    string grpId = JsonHelper.GetString(snapshot, "groupId", "") ?? "";
                    if (string.Equals(grpId, "default", StringComparison.OrdinalIgnoreCase)) grpId = "";
                    meta.groupId = grpId;
                }

                string profId = JsonHelper.GetString(snapshot, "profileId", null);
                if (!string.IsNullOrWhiteSpace(profId)) meta.profileId = profId;

                string agName = JsonHelper.GetString(snapshot, "agentName", null);
                if (!string.IsNullOrWhiteSpace(agName)) meta.agentName = agName;

                string acpSid = JsonHelper.GetString(snapshot, "acpSessionId", null);
                if (!string.IsNullOrWhiteSpace(acpSid)) meta.acpSessionId = acpSid;

                string docTitle = JsonHelper.GetString(snapshot, "documentTitle", null);
                if (!string.IsNullOrWhiteSpace(docTitle)) meta.documentTitle = docTitle;

                string docPath = JsonHelper.GetString(snapshot, "documentPath", null);
                if (!string.IsNullOrWhiteSpace(docPath)) meta.documentPath = docPath;

                string cwd = JsonHelper.GetString(snapshot, "cwd", null);
                if (!string.IsNullOrWhiteSpace(cwd)) meta.cwd = cwd;

                meta.turnCount = userTurns;
                if (!string.IsNullOrEmpty(latestPreview)) meta.preview = latestPreview;
                meta.updatedAt = now;

                SaveIndexLocked();

                var fullRecord = meta.ToMetaDictionary();
                fullRecord["entries"] = entries;
                if (snapshot.ContainsKey("contextNativeUsed") && snapshot["contextNativeUsed"] != null)
                    fullRecord["contextNativeUsed"] = JsonHelper.GetInt(snapshot, "contextNativeUsed", 0);
                if (snapshot.ContainsKey("contextNativeSize") && snapshot["contextNativeSize"] != null)
                    fullRecord["contextNativeSize"] = JsonHelper.GetInt(snapshot, "contextNativeSize", 0);
                File.WriteAllText(GetConversationFilePath(meta.id), JsonHelper.Serialize(fullRecord), new UTF8Encoding(false));
                return meta.ToMetaDictionary();
            }
        }

        public ConversationMeta UpdateConversationMeta(
            string convId,
            string newTitle = null,
            string newGroupId = null,
            bool? pinned = null,
            bool? tabOpen = null,
            string acpSessionId = null,
            string profileId = null,
            string agentName = null,
            string cwd = null)
        {
            lock (_sync)
            {
                ConversationMeta target = null;
                foreach (var c in _conversations)
                {
                    if (string.Equals(c.id, convId, StringComparison.OrdinalIgnoreCase))
                    {
                        target = c;
                        break;
                    }
                }
                if (target == null) return null;

                if (!string.IsNullOrWhiteSpace(newTitle)) target.title = newTitle.Trim();
                if (newGroupId != null)
                {
                    string g = newGroupId.Trim();
                    if (string.Equals(g, "default", StringComparison.OrdinalIgnoreCase)) g = "";
                    target.groupId = g;
                }
                if (pinned.HasValue) target.pinned = pinned.Value;
                if (tabOpen.HasValue) target.tabOpen = tabOpen.Value;
                if (acpSessionId != null) target.acpSessionId = acpSessionId;
                if (!string.IsNullOrWhiteSpace(profileId)) target.profileId = profileId;
                if (!string.IsNullOrWhiteSpace(agentName)) target.agentName = agentName;
                if (!string.IsNullOrWhiteSpace(cwd)) target.cwd = cwd;

                SaveIndexLocked();

                string file = GetConversationFilePath(target.id);
                if (File.Exists(file))
                {
                    try
                    {
                        var detail = JsonHelper.DeserializeObject(File.ReadAllText(file, Encoding.UTF8));
                        if (detail != null)
                        {
                            detail["title"] = target.title;
                            detail["groupId"] = target.groupId;
                            detail["tabOpen"] = target.tabOpen;
                            detail["pinned"] = target.pinned;
                            detail["acpSessionId"] = target.acpSessionId;
                            detail["profileId"] = target.profileId;
                            detail["agentName"] = target.agentName;
                            detail["cwd"] = target.cwd;
                            File.WriteAllText(file, JsonHelper.Serialize(detail), new UTF8Encoding(false));
                        }
                    }
                    catch { }
                }

                return target;
            }
        }

        /// <summary>
        /// Closes a tab from the active tab strip. If the conversation has 0 turns and no content, deletes the empty tab;
        /// otherwise marks `tabOpen = false` so it stays safely archived in `🕒` Session History.
        /// </summary>
        public void CloseConversationTab(string convId)
        {
            lock (_sync)
            {
                var meta = GetConversationMeta(convId);
                if (meta == null) return;

                if (meta.turnCount == 0 && string.IsNullOrEmpty(meta.preview) && !meta.pinned)
                {
                    DeleteConversation(convId);
                }
                else
                {
                    UpdateConversationMeta(convId, tabOpen: false);
                }
            }
        }

        public bool DeleteConversation(string convId)
        {
            lock (_sync)
            {
                int removed = _conversations.RemoveAll(c => string.Equals(c.id, convId, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    SaveIndexLocked();
                    string file = GetConversationFilePath(convId);
                    try { if (File.Exists(file)) File.Delete(file); } catch { }
                    return true;
                }
                return false;
            }
        }

        public SessionTabGroup UpsertSessionGroup(
            string id,
            string name,
            string color,
            bool? collapsed,
            string docTitle,
            string docPath,
            string assignConvId = null)
        {
            lock (_sync)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    id = "grp_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                }

                SessionTabGroup existing = null;
                foreach (var g in _groups)
                {
                    if (string.Equals(g.id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        existing = g;
                        break;
                    }
                }

                if (existing == null)
                {
                    existing = new SessionTabGroup
                    {
                        id = id,
                        name = string.IsNullOrWhiteSpace(name) ? "Group" : name.Trim(),
                        color = string.IsNullOrWhiteSpace(color) ? "#22c55e" : color.Trim(),
                        collapsed = collapsed ?? false,
                        documentTitle = docTitle ?? "",
                        documentPath = docPath ?? "",
                        createdAt = DateTime.Now.ToString("o")
                    };
                    _groups.Add(existing);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(name)) existing.name = name.Trim();
                    if (!string.IsNullOrWhiteSpace(color)) existing.color = color.Trim();
                    if (collapsed.HasValue) existing.collapsed = collapsed.Value;
                }

                SaveGroupsLocked();

                if (!string.IsNullOrWhiteSpace(assignConvId))
                {
                    UpdateConversationMeta(assignConvId, newGroupId: existing.id, tabOpen: true);
                }

                return existing;
            }
        }

        public bool DeleteOrUngroupSessionGroup(string groupId, bool closeTabsInGroup = false)
        {
            if (string.IsNullOrWhiteSpace(groupId)) return false;
            lock (_sync)
            {
                int removed = _groups.RemoveAll(g => string.Equals(g.id, groupId, StringComparison.OrdinalIgnoreCase));
                if (removed <= 0) return false;
                SaveGroupsLocked();

                var toDeleteEmptyIds = new List<string>();
                foreach (var c in _conversations)
                {
                    if (string.Equals(c.groupId, groupId, StringComparison.OrdinalIgnoreCase))
                    {
                        c.groupId = "";
                        if (closeTabsInGroup)
                        {
                            if (c.turnCount == 0 && string.IsNullOrEmpty(c.preview) && !c.pinned)
                                toDeleteEmptyIds.Add(c.id);
                            else
                                c.tabOpen = false;
                        }
                    }
                }

                foreach (string eid in toDeleteEmptyIds)
                {
                    _conversations.RemoveAll(x => x.id == eid);
                    string f = GetConversationFilePath(eid);
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
                }

                SaveIndexLocked();
                return true;
            }
        }

        public string BuildConversationReplayContext(string convId, int maxEntries = 16, int maxTotalChars = 8000)
        {
            lock (_sync)
            {
                var detail = LoadConversationInternalLocked(convId, reopenTab: false);
                if (detail == null) return "";

                var entries = JsonHelper.GetList(detail, "entries");
                if (entries == null || entries.Count == 0) return "";

                var dialogueLines = new List<string>();
                int endExclusive = entries.Count;
                if (endExclusive > 0 && entries[endExclusive - 1] is IDictionary<string, object> lastEntry &&
                    JsonHelper.GetString(lastEntry, "kind", "") == "user")
                {
                    endExclusive--;
                }

                for (int i = 0; i < endExclusive; i++)
                {
                    if (entries[i] is IDictionary<string, object> eDict)
                    {
                        string kind = JsonHelper.GetString(eDict, "kind", "");
                        string txt = (JsonHelper.GetString(eDict, "text", "") ?? "").Trim();
                        if (string.IsNullOrEmpty(txt)) continue;

                        if (kind == "user")
                        {
                            if (txt.Length > 800) txt = txt.Substring(0, 800) + "...";
                            dialogueLines.Add("User: " + txt);
                        }
                        else if (kind == "assistant")
                        {
                            if (txt.Length > 1200) txt = txt.Substring(0, 1200) + "...";
                            dialogueLines.Add("Assistant: " + txt);
                        }
                    }
                }

                if (dialogueLines.Count == 0) return "";

                int startIdx = Math.Max(0, dialogueLines.Count - maxEntries);
                var sb = new StringBuilder();
                sb.AppendLine("<prior_conversation_history>");
                for (int i = startIdx; i < dialogueLines.Count; i++)
                {
                    if (sb.Length + dialogueLines[i].Length > maxTotalChars) break;
                    sb.AppendLine(dialogueLines[i]);
                }
                sb.Append("</prior_conversation_history>");
                return sb.ToString();
            }
        }

        private static string CompactSingleLine(string text, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var sb = new StringBuilder(Math.Min(text.Length, maxLen + 8));
            bool prevSpace = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    if (!prevSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
                if (sb.Length >= maxLen + 2) break;
            }
            string clean = sb.ToString().Trim();
            return clean.Length > maxLen ? clean.Substring(0, maxLen) + "…" : clean;
        }
    }
}
