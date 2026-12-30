using System;
using System.Collections.Generic;
using System.IO;
using EPDM.Interop.epdm;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates native SOLIDWORKS PDM (Enterprise PDM / PDM Standard & Professional) operations via EPDM.Interop.epdm:
    /// - Local Vault view discovery & automatic login (`pdm_vaults`)
    /// - File PDM status, version, lock owner & workflow transitions inspection (`pdm_status`)
    /// - Check Out / Lock (`pdm_checkout`, single or recursive reference tree)
    /// - Check In / Unlock (`pdm_checkin`, auto-saves open SW doc + single or batch reference tree check-in)
    /// - Undo Check Out (`pdm_undo_checkout`)
    /// - Get Latest / Specific Historical Version (`pdm_get_version`)
    /// - Data Card Variables Read & Write (`pdm_card_vars`)
    /// - Reference Tree: Contains (child BOM) & Where Used (parent assemblies/drawings) (`pdm_references`)
    /// - Workflow State Change / Approval Transition (`pdm_workflow`)
    /// - High-speed Vault Search by filename, folder, state, lock status & card variables (`pdm_search`)
    /// - File Version & State History (`pdm_history`)
    /// - Add / Archive external exported files (DXF/PDF/STEP/SLDPRT) into a PDM Vault folder (`pdm_add_file`)
    /// </summary>
    internal static class PdmVaultModule
    {
        #region Vault Connection & File Resolution Helpers

        private static IEdmVault8 CreateAndConnectVault(string vaultName, string pathHint, IDictionary<string, object> args = null)
        {
            var vault = (IEdmVault8)new EdmVault5();

            if (string.IsNullOrWhiteSpace(vaultName) && !string.IsNullOrWhiteSpace(pathHint))
            {
                vaultName = SwModuleHelpers.Safe(() => vault.GetVaultNameFromPath(Path.GetFullPath(pathHint)), "");
            }

            if (string.IsNullOrWhiteSpace(vaultName))
            {
                vault.GetVaultViews(out EdmViewInfo[] views, false);
                if (views != null && views.Length > 0)
                {
                    // Prefer an already logged-in vault view, otherwise first configured local view
                    foreach (var v in views)
                    {
                        if (v.mbLoggedIn != 0)
                        {
                            vaultName = v.mbsVaultName;
                            break;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(vaultName))
                    {
                        vaultName = views[0].mbsVaultName;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(vaultName))
            {
                throw new InvalidOperationException("本机未检测到任何 SOLIDWORKS PDM 本地库视图，或路径不在 PDM 库视图内。");
            }

            string explicitUser = JsonHelper.GetString(args, "username", null);
            string explicitPass = JsonHelper.GetString(args, "password", "");

            if (!string.IsNullOrWhiteSpace(explicitUser))
            {
                vault.Login(explicitUser, explicitPass ?? "", vaultName);
            }
            else if (!vault.IsLoggedIn)
            {
                vault.LoginAuto(vaultName, 0);
            }

            if (!vault.IsLoggedIn)
            {
                throw new InvalidOperationException($"未能自动登录 PDM 库 `{vaultName}`（请先在 Windows 资源管理器中登录一次该 PDM 视图，或在参数中提供 username / password）。");
            }

            return vault;
        }

        private static string ResolveTargetFilePath(ISldWorks swApp, Dictionary<string, object> args)
        {
            string path = JsonHelper.GetString(args, "path", null) ?? JsonHelper.GetString(args, "filePath", null);
            if (!string.IsNullOrWhiteSpace(path))
            {
                return Path.GetFullPath(path);
            }

            var doc = swApp?.ActiveDoc as IModelDoc2;
            string activePath = SwModuleHelpers.Safe(() => doc?.GetPathName(), "");
            if (!string.IsNullOrWhiteSpace(activePath))
            {
                return Path.GetFullPath(activePath);
            }

            throw new InvalidOperationException("请传入目标文件路径 path，或在 SOLIDWORKS 中打开一个位于 PDM 库内的文档。");
        }

        private static IEdmFile5 RequirePdmFile(IEdmVault8 vault, string fullPath, out IEdmFolder5 parentFolder)
        {
            parentFolder = null;
            var file = vault.GetFileFromPath(fullPath, out parentFolder);
            if (file == null || parentFolder == null)
            {
                throw new InvalidOperationException($"文件不在 PDM 库 `{vault.Name}` 中（或尚未添加到库）: {fullPath}");
            }
            return file;
        }

        private static Dictionary<string, object> BuildFileStatusDict(IEdmFile5 file, IEdmFolder5 folder)
        {
            object folderIdArg = folder.ID;
            int localVer = SwModuleHelpers.Safe(() => file.GetLocalVersionNo(ref folderIdArg), 0);
            int latestVer = SwModuleHelpers.Safe(() => file.CurrentVersion, 0);
            bool isModifiedWorkingCopy = localVer < 0 && file.IsLocked;
            var state = SwModuleHelpers.Safe(() => file.CurrentState, null);

            var transitions = new List<string>();
            if (state != null)
            {
                try
                {
                    var pos = state.GetFirstTransitionPosition(true);
                    while (pos != null && !pos.IsNull)
                    {
                        var tr = state.GetNextTransition(pos);
                        if (tr != null && !string.IsNullOrEmpty(tr.Name))
                        {
                            string toState = SwModuleHelpers.Safe(() => tr.ToState?.Name, "");
                            transitions.Add(string.IsNullOrEmpty(toState) ? tr.Name : $"{tr.Name} (-> {toState})");
                        }
                    }
                }
                catch { }
            }

            return new Dictionary<string, object>
            {
                ["fileId"] = file.ID,
                ["folderId"] = folder.ID,
                ["vaultName"] = SwModuleHelpers.Safe(() => file.Vault?.Name, ""),
                ["fileName"] = file.Name,
                ["folderPath"] = folder.LocalPath,
                ["localPath"] = Path.Combine(folder.LocalPath, file.Name),
                ["isCheckedOut"] = file.IsLocked,
                ["checkedOutBy"] = SwModuleHelpers.Safe(() => file.LockedByUser?.Name, ""),
                ["checkedOutOnComputer"] = SwModuleHelpers.Safe(() => file.LockedOnComputer, ""),
                ["localVersion"] = localVer,
                ["latestVersion"] = latestVer,
                ["localModifiedWorkingCopy"] = isModifiedWorkingCopy,
                ["isLatestVersionOnLocal"] = isModifiedWorkingCopy || (localVer >= latestVer && latestVer > 0),
                ["currentRevision"] = SwModuleHelpers.Safe(() => file.CurrentRevision, ""),
                ["workflowState"] = SwModuleHelpers.Safe(() => state?.Name, ""),
                ["availableTransitions"] = transitions
            };
        }

        #endregion

        #region 1. List Local PDM Vault Views (`pdm_vaults`)

        public static Dictionary<string, object> ListVaults(ISldWorks swApp)
        {
            var vault = (IEdmVault8)new EdmVault5();
            vault.GetVaultViews(out EdmViewInfo[] views, false);

            var viewList = new List<Dictionary<string, object>>();
            if (views != null)
            {
                foreach (var v in views)
                {
                    viewList.Add(new Dictionary<string, object>
                    {
                        ["vaultName"] = v.mbsVaultName ?? "",
                        ["localViewPath"] = v.mbsPath ?? "",
                        ["isLoggedIn"] = v.mbLoggedIn != 0,
                        ["vaultId"] = v.mbsVaultID ?? ""
                    });
                }
            }

            string activeDocPath = SwModuleHelpers.Safe(() => (swApp?.ActiveDoc as IModelDoc2)?.GetPathName(), "");
            string activeDocVault = !string.IsNullOrWhiteSpace(activeDocPath)
                ? SwModuleHelpers.Safe(() => vault.GetVaultNameFromPath(activeDocPath), "")
                : "";

            return SwModuleHelpers.Ok("pdm_vaults", $"本机共检测到 {viewList.Count} 个 SOLIDWORKS PDM 库视图", new Dictionary<string, object>
            {
                ["count"] = viewList.Count,
                ["activeDocVault"] = activeDocVault ?? "",
                ["vaults"] = viewList
            });
        }

        #endregion

        #region 2. Inspect File PDM Status (`pdm_status`)

        public static Dictionary<string, object> GetFileStatus(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            string vaultName = JsonHelper.GetString(args, "vault", null);
            var vault = CreateAndConnectVault(vaultName, fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            var info = BuildFileStatusDict(file, folder);
            string lockText = file.IsLocked ? $"已由 {info["checkedOutBy"]} 检出" : "未检出(只读)";
            bool isModCopy = JsonHelper.GetBool(info, "localModifiedWorkingCopy", false);
            string verText = isModCopy ? $"本地检出工作副本(基线 V{info["latestVersion"]})" : $"版本 V{info["localVersion"]}/V{info["latestVersion"]}";
            return SwModuleHelpers.Ok("pdm_status", $"{file.Name}: {verText} · 状态 `{info["workflowState"]}` · {lockText}", info);
        }

        #endregion

        #region 3. Check Out / Check In / Undo Check Out / Get Version

        public static Dictionary<string, object> CheckOut(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            bool includeRefs = JsonHelper.GetBool(args, "includeReferences", false);
            var checkedOutFiles = new List<string>();
            var alreadyLocked = new List<string>();

            void TryLockOne(IEdmFile5 f, int fFolderId)
            {
                f.Refresh();
                if (f.IsLocked)
                {
                    alreadyLocked.Add($"{f.Name} (由 {SwModuleHelpers.Safe(() => f.LockedByUser?.Name, "他人")} 检出)");
                    return;
                }
                f.LockFile(fFolderId, 0, 0);
                checkedOutFiles.Add(f.Name);
            }

            if (includeRefs)
            {
                var refRoot = file.GetReferenceTree(folder.ID, 0);
                string proj = "";
                var pos = refRoot.GetFirstChildPosition(ref proj, true, true, 0);
                while (pos != null && !pos.IsNull)
                {
                    var childRef = refRoot.GetNextChild(pos);
                    if (childRef?.File != null && childRef.Folder != null)
                    {
                        TryLockOne(childRef.File, childRef.Folder.ID);
                    }
                }
            }

            TryLockOne(file, folder.ID);
            file.Refresh();

            return SwModuleHelpers.Ok("pdm_checkout", $"检出完成：新检出 {checkedOutFiles.Count} 个文件", new Dictionary<string, object>
            {
                ["checkedOut"] = checkedOutFiles,
                ["alreadyLocked"] = alreadyLocked,
                ["status"] = BuildFileStatusDict(file, folder)
            });
        }

        public static Dictionary<string, object> CheckIn(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            string comment = JsonHelper.GetString(args, "comment", "Checked in via SolidWorks ACP Agent");
            bool keepCheckedOut = JsonHelper.GetBool(args, "keepCheckedOut", false);
            bool includeRefs = JsonHelper.GetBool(args, "includeReferences", true);

            // Auto-save active/open document in SolidWorks before PDM check-in so latest CAD modifications are saved to disk!
            TrySaveOpenDocBeforeCheckIn(swApp, fullPath);

            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            var checkedInNames = new List<string>();

            if (includeRefs)
            {
                // Use IEdmBatchUnlock2 to cleanly check in parent + any locked child references in dependency order
                var batchUnlocker = vault.CreateUtility(EdmUtility.EdmUtil_BatchUnlock) as IEdmBatchUnlock2;
                if (batchUnlocker != null)
                {
                    var selItems = new EdmSelItem[1];
                    selItems[0].mlDocID = file.ID;
                    selItems[0].mlProjID = folder.ID;
                    batchUnlocker.AddSelection((EdmVault5)vault, ref selItems);
                    int flags = (int)EdmUnlockBuildTreeFlags.Eubtf_MayUnlock
                                | (int)EdmUnlockBuildTreeFlags.Eubtf_RefreshFileListing
                                | (int)EdmUnlockBuildTreeFlags.Eubtf_SkipOpenFileChecks;
                    if (keepCheckedOut) flags |= (int)EdmUnlockBuildTreeFlags.Eubtf_MayUnlockWithLatest;

                    batchUnlocker.CreateTree(0, flags, null);
                    batchUnlocker.Comment = comment ?? "";

                    var fileList = batchUnlocker.GetFileList(1); // 1 = EdmUnlockFileListFlags
                    if (fileList != null)
                    {
                        var lPos = fileList.GetHeadPosition();
                        while (lPos != null && !lPos.IsNull)
                        {
                            fileList.GetNext(lPos, out string selPath, out int _, out int _);
                            if (!string.IsNullOrEmpty(selPath))
                            {
                                checkedInNames.Add(Path.GetFileName(selPath));
                            }
                        }
                    }

                    batchUnlocker.UnlockFiles(0, null);
                    file.Refresh();

                    if (keepCheckedOut && !file.IsLocked)
                    {
                        file.LockFile(folder.ID, 0, 0);
                        file.Refresh();
                    }

                    return SwModuleHelpers.Ok("pdm_checkin", $"PDM 批量检入完成（备注: `{comment}`），最新版本号: {file.CurrentVersion}", new Dictionary<string, object>
                    {
                        ["checkedInFiles"] = checkedInNames,
                        ["comment"] = comment,
                        ["status"] = BuildFileStatusDict(file, folder)
                    });
                }
            }

            if (!file.IsLocked)
            {
                throw new InvalidOperationException($"文件 `{file.Name}` 当前未处于检出状态，无需检入。");
            }

            file.UnlockFile(0, comment ?? "", 0, null);
            file.Refresh();
            if (keepCheckedOut && !file.IsLocked)
            {
                file.LockFile(folder.ID, 0, 0);
                file.Refresh();
            }

            checkedInNames.Add(file.Name);
            return SwModuleHelpers.Ok("pdm_checkin", $"文件 `{file.Name}` 已检入 PDM（新版本 V{file.CurrentVersion}）", new Dictionary<string, object>
            {
                ["checkedInFiles"] = checkedInNames,
                ["comment"] = comment,
                ["status"] = BuildFileStatusDict(file, folder)
            });
        }

        public static Dictionary<string, object> UndoCheckOut(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            bool getLatest = JsonHelper.GetBool(args, "replaceLocalWithLatest", true);

            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            if (!file.IsLocked)
            {
                return SwModuleHelpers.Ok("pdm_undo_checkout", $"文件 `{file.Name}` 当前未检出，无需撤销", BuildFileStatusDict(file, folder));
            }

            file.UndoLockFile(0, getLatest);
            file.Refresh();

            return SwModuleHelpers.Ok("pdm_undo_checkout", $"已撤销 `{file.Name}` 的检出状态", BuildFileStatusDict(file, folder));
        }

        public static Dictionary<string, object> GetVersion(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            int targetVersion = JsonHelper.GetInt(args, "version", 0); // 0 = latest version

            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            object verArg = targetVersion > 0 ? targetVersion : file.CurrentVersion;
            object folderArg = folder.ID;
            // EdmGetFlag.Egf_RefreshCache = 2 / Egf_GetAll = 1
            file.GetFileCopy(0, ref verArg, ref folderArg, 1, "");
            file.Refresh();

            return SwModuleHelpers.Ok("pdm_get_version", $"已获取 `{file.Name}` 版本 V{verArg} 到本地视图", BuildFileStatusDict(file, folder));
        }

        private static void TrySaveOpenDocBeforeCheckIn(ISldWorks swApp, string fullPath)
        {
            if (swApp == null) return;
            try
            {
                if (swApp.GetDocuments() is object[] docs)
                {
                    foreach (object dObj in docs)
                    {
                        if (dObj is IModelDoc2 d && string.Equals(d.GetPathName(), fullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            int e = 0, w = 0;
                            d.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        #endregion

        #region 4. Data Card Variables (`pdm_card_vars`)

        public static Dictionary<string, object> CardVariables(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            string config = JsonHelper.GetString(args, "configuration", "@");
            var enumVar = (IEdmEnumeratorVariable8)file.GetEnumeratorVariable(fullPath);

            // Discover all actual defined data card variables in this PDM vault
            var vaultDefinedVars = new List<string>();
            try
            {
                var varMgr = (vault as IEdmVariableMgr5) ?? (vault.CreateUtility(EdmUtility.EdmUtil_VariableMgr) as IEdmVariableMgr5);
                if (varMgr != null)
                {
                    var vPos = varMgr.GetFirstVariablePosition();
                    while (vPos != null && !vPos.IsNull)
                    {
                        var vDef = varMgr.GetNextVariable(vPos);
                        if (vDef != null && !string.IsNullOrWhiteSpace(vDef.Name))
                        {
                            vaultDefinedVars.Add(vDef.Name);
                        }
                    }
                }
            }
            catch { }

            try
            {
                var toSet = JsonHelper.GetDict(args, "set");
                var written = new List<string>();
                if (toSet != null && toSet.Count > 0)
                {
                    if (!file.IsLocked)
                    {
                        throw new InvalidOperationException($"写入 PDM 数据卡变量前需要先检出文件 `{file.Name}`（可先调用 pdm_checkout）。");
                    }

                    foreach (var kv in toSet)
                    {
                        object valObj = Convert.ToString(kv.Value ?? "");
                        try
                        {
                            enumVar.SetVar(kv.Key, config, ref valObj, false);
                            written.Add(kv.Key);
                        }
                        catch (Exception ex)
                        {
                            string hint = vaultDefinedVars.Count > 0
                                ? $"（当前 PDM 库已定义的卡变量包括: {string.Join(", ", vaultDefinedVars)}）"
                                : "";
                            throw new InvalidOperationException($"写入数据卡变量 `{kv.Key}` 失败: {ex.Message}{hint}");
                        }
                    }
                    enumVar.Flush();
                }

                // Determine variable names to read: explicit `names` or all vault-defined variables!
                var namesToRead = new List<string>();
                var reqNames = JsonHelper.GetList(args, "names");
                if (reqNames != null && reqNames.Count > 0)
                {
                    foreach (object n in reqNames) if (n != null) namesToRead.Add(Convert.ToString(n));
                }
                else if (vaultDefinedVars.Count > 0)
                {
                    namesToRead.AddRange(vaultDefinedVars);
                }
                else
                {
                    namesToRead.AddRange(new[]
                    {
                        "Number", "PartNo", "Part Number", "Description", "Revision", "Title", "Subject",
                        "Author", "Project", "Material", "Finish", "Vendor", "Weight", "Mass",
                        "代号", "图号", "编码", "物料编码", "名称", "描述", "规格", "版本", "材料", "材质"
                    });
                }

                var readValues = new Dictionary<string, object>();
                string[] configsToProbe = string.Equals(config, "@", StringComparison.Ordinal)
                    ? new[] { "@", "", "Default", "默认" }
                    : new[] { config, "@" };

                foreach (string varName in namesToRead)
                {
                    foreach (string cfg in configsToProbe)
                    {
                        try
                        {
                            object val = null;
                            bool got = false;
                            try { got = enumVar.GetVarFromDb(varName, cfg, out val); } catch { }
                            if (!got)
                            {
                                try { got = enumVar.GetVar(varName, cfg, out val); } catch { }
                            }
                            if (got)
                            {
                                string strVal = Convert.ToString(val ?? "");
                                if (!string.IsNullOrWhiteSpace(strVal))
                                {
                                    readValues[varName] = val;
                                    break;
                                }
                            }
                        }
                        catch { }
                    }
                }

                return SwModuleHelpers.Ok("pdm_card_vars",
                    written.Count > 0
                        ? $"已更新 {written.Count} 个数据卡变量"
                        : $"已读取 {readValues.Count} 个非空数据卡变量（库共定义 {vaultDefinedVars.Count} 个变量）",
                    new Dictionary<string, object>
                    {
                        ["fileName"] = file.Name,
                        ["configuration"] = config,
                        ["written"] = written,
                        ["variables"] = readValues,
                        ["definedVaultVariables"] = vaultDefinedVars
                    });
            }
            finally
            {
                try { enumVar.CloseFile(true); } catch { }
            }
        }

        #endregion

        #region 5. Reference Tree: Contains & Where Used (`pdm_references`)

        public static Dictionary<string, object> GetReferences(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            int version = JsonHelper.GetInt(args, "version", 0);
            bool recursive = JsonHelper.GetBool(args, "recursive", false);

            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            var refRoot = file.GetReferenceTree(folder.ID, version);

            // 1. Contains (Child references)
            var contains = new List<Dictionary<string, object>>();
            var visitedChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectChildren(IEdmReference5 node, int depth)
            {
                if (node == null || depth > (recursive ? 6 : 1)) return;
                string proj = "";
                var pos = node.GetFirstChildPosition(ref proj, depth == 1, true, 0);
                while (pos != null && !pos.IsNull)
                {
                    var child = node.GetNextChild(pos);
                    if (child == null) continue;
                    string cPath = SwModuleHelpers.Safe(() => child.FoundPath, child.Name);
                    if (visitedChildren.Add($"{depth}:{cPath}"))
                    {
                        contains.Add(new Dictionary<string, object>
                        {
                            ["name"] = child.Name,
                            ["path"] = cPath,
                            ["refCount"] = SwModuleHelpers.Safe(() => (child as IEdmReference10)?.RefCount ?? 1, 1),
                            ["version"] = SwModuleHelpers.Safe(() => child.VersionRef, 0),
                            ["isCheckedOut"] = SwModuleHelpers.Safe(() => child.IsLocked, false),
                            ["workflowState"] = SwModuleHelpers.Safe(() => child.File?.CurrentState?.Name, ""),
                            ["depth"] = depth
                        });
                        if (recursive && contains.Count < 300)
                        {
                            CollectChildren(child, depth + 1);
                        }
                    }
                }
            }
            CollectChildren(refRoot, 1);

            // 2. Where Used (Parent assemblies & 2D drawings referencing this file!)
            var whereUsed = new List<Dictionary<string, object>>();
            var pPos = refRoot.GetFirstParentPosition(version, false);
            while (pPos != null && !pPos.IsNull)
            {
                var parent = refRoot.GetNextParent(pPos);
                if (parent != null)
                {
                    whereUsed.Add(new Dictionary<string, object>
                    {
                        ["name"] = parent.Name,
                        ["path"] = SwModuleHelpers.Safe(() => parent.FoundPath, ""),
                        ["isCheckedOut"] = SwModuleHelpers.Safe(() => parent.IsLocked, false),
                        ["workflowState"] = SwModuleHelpers.Safe(() => parent.File?.CurrentState?.Name, "")
                    });
                }
            }

            return SwModuleHelpers.Ok("pdm_references",
                $"`{file.Name}` 包含 {contains.Count} 项子引用，被 {whereUsed.Count} 个上级装配/工程图引用（Where Used）",
                new Dictionary<string, object>
                {
                    ["fileName"] = file.Name,
                    ["containsCount"] = contains.Count,
                    ["contains"] = contains,
                    ["whereUsedCount"] = whereUsed.Count,
                    ["whereUsed"] = whereUsed
                });
        }

        #endregion

        #region 6. Workflow Transition, Search, History & Add File

        public static Dictionary<string, object> ChangeWorkflowState(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            string transitionOrState = JsonHelper.GetString(args, "transition", null) ?? JsonHelper.GetString(args, "targetState", "");
            string comment = JsonHelper.GetString(args, "comment", "Workflow transition via SolidWorks ACP Agent");

            if (string.IsNullOrWhiteSpace(transitionOrState))
            {
                throw new InvalidOperationException("请传入目标流转名称 transition 或目标工作流状态 targetState（可先用 pdm_status 查看 availableTransitions）。");
            }

            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out IEdmFolder5 folder);

            if (file.IsLocked)
            {
                throw new InvalidOperationException($"执行工作流状态流转前，请先将文件 `{file.Name}` 检入（pdm_checkin）。");
            }

            object stateArg = transitionOrState;
            // Search matching transition or destination state name on CurrentState
            var curState = file.CurrentState;
            if (curState != null)
            {
                var pos = curState.GetFirstTransitionPosition(true);
                while (pos != null && !pos.IsNull)
                {
                    var tr = curState.GetNextTransition(pos);
                    if (tr == null) continue;
                    string toName = SwModuleHelpers.Safe(() => tr.ToState?.Name, "");
                    if (string.Equals(tr.Name, transitionOrState, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(toName, transitionOrState, StringComparison.OrdinalIgnoreCase))
                    {
                        stateArg = toName;
                        break;
                    }
                }
            }

            file.ChangeState(ref stateArg, folder.ID, comment ?? "", 0, 0);
            file.Refresh();

            return SwModuleHelpers.Ok("pdm_workflow", $"`{file.Name}` 工作流状态已流转为 `{file.CurrentState?.Name}`", BuildFileStatusDict(file, folder));
        }

        public static Dictionary<string, object> SearchVault(ISldWorks swApp, Dictionary<string, object> args)
        {
            string folderHint = JsonHelper.GetString(args, "folderPath", null);
            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), folderHint, args);

            var search = (IEdmSearch6)vault.CreateSearch();
            search.Clear();
            search.FindFiles = true;
            search.FindFolders = JsonHelper.GetBool(args, "includeFolders", false);
            search.Recursive = JsonHelper.GetBool(args, "recursive", true);

            string pattern = JsonHelper.GetString(args, "query", null) ?? JsonHelper.GetString(args, "fileName", "%");
            if (!pattern.Contains("%") && !pattern.Contains("*"))
            {
                pattern = "%" + pattern + "%";
            }
            pattern = pattern.Replace('*', '%');
            search.FileName = pattern;

            if (!string.IsNullOrWhiteSpace(folderHint))
            {
                var startFolder = vault.GetFolderFromPath(Path.GetFullPath(folderHint));
                if (startFolder != null) search.StartFolderID = startFolder.ID;
            }
            else
            {
                search.StartFolderID = vault.RootFolderID;
            }

            string stateFilter = JsonHelper.GetString(args, "state", null);
            if (!string.IsNullOrWhiteSpace(stateFilter))
            {
                object stObj = stateFilter;
                search.set_State(ref stObj);
            }

            if (JsonHelper.GetBool(args, "onlyCheckedOut", false))
            {
                search.FindLockedFiles = true;
                search.FindUnlockedFiles = false;
            }

            var varFilters = JsonHelper.GetDict(args, "variables");
            if (varFilters != null)
            {
                foreach (var kv in varFilters)
                {
                    object kObj = kv.Key;
                    object vObj = Convert.ToString(kv.Value ?? "");
                    search.AddVariable(ref kObj, ref vObj);
                }
            }

            int maxResults = Math.Max(1, Math.Min(200, JsonHelper.GetInt(args, "limit", 50)));
            var items = new List<Dictionary<string, object>>();

            var res = search.GetFirstResult();
            while (res != null && items.Count < maxResults)
            {
                items.Add(new Dictionary<string, object>
                {
                    ["fileId"] = res.ID,
                    ["name"] = res.Name,
                    ["path"] = res.Path,
                    ["version"] = res.Version,
                    ["workflowState"] = res.StateName ?? "",
                    ["isCheckedOut"] = res.LockedByUserID != 0,
                    ["checkedOutBy"] = res.LockedByUserName ?? "",
                    ["fileSize"] = res.FileSize
                });
                res = search.GetNextResult();
            }

            return SwModuleHelpers.Ok("pdm_search", $"在 PDM 库 `{vault.Name}` 中检索到 {items.Count} 条匹配项", new Dictionary<string, object>
            {
                ["vaultName"] = vault.Name,
                ["count"] = items.Count,
                ["results"] = items
            });
        }

        public static Dictionary<string, object> GetFileHistory(ISldWorks swApp, Dictionary<string, object> args)
        {
            string fullPath = ResolveTargetFilePath(swApp, args);
            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), fullPath, args);
            var file = RequirePdmFile(vault, fullPath, out _);

            var histUtil = (IEdmHistory)vault.CreateUtility(EdmUtility.EdmUtil_History);
            histUtil.AddFile(file.ID);
            int types = (int)EdmHistoryType.Edmhist_FileVersion
                        | (int)EdmHistoryType.Edmhist_FileState
                        | (int)EdmHistoryType.Edmhist_FileRevision;
            EdmHistoryItem[] rawItems = null;
            histUtil.GetHistory(ref rawItems, types);

            var history = new List<Dictionary<string, object>>();
            if (rawItems != null)
            {
                int cap = Math.Min(rawItems.Length, Math.Max(5, JsonHelper.GetInt(args, "limit", 30)));
                for (int i = 0; i < cap; i++)
                {
                    var h = rawItems[i];
                    history.Add(new Dictionary<string, object>
                    {
                        ["type"] = h.meType.ToString().Replace("Edmhist_", ""),
                        ["version"] = h.mlVersion,
                        ["user"] = h.mbsUserName ?? "",
                        ["date"] = h.moDate.ToString("yyyy-MM-dd HH:mm:ss"),
                        ["item"] = h.mbsItemName ?? "",
                        ["comment"] = h.mbsComment ?? ""
                    });
                }
            }

            return SwModuleHelpers.Ok("pdm_history", $"已读取 `{file.Name}` 的 {history.Count} 条历史记录", new Dictionary<string, object>
            {
                ["fileName"] = file.Name,
                ["history"] = history
            });
        }

        public static Dictionary<string, object> AddFileToVault(Dictionary<string, object> args)
        {
            string srcPath = JsonHelper.GetString(args, "sourcePath", "");
            string targetFolder = JsonHelper.GetString(args, "targetFolder", "");
            string comment = JsonHelper.GetString(args, "comment", "Archived into PDM via SolidWorks ACP Agent");
            bool autoCheckIn = JsonHelper.GetBool(args, "autoCheckIn", true);

            if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
            {
                throw new InvalidOperationException($"待入库源文件不存在: {srcPath}");
            }

            string fullSrc = Path.GetFullPath(srcPath);
            string destFolderStr = string.IsNullOrWhiteSpace(targetFolder)
                ? Path.GetDirectoryName(fullSrc)
                : Path.GetFullPath(targetFolder);

            var vault = CreateAndConnectVault(JsonHelper.GetString(args, "vault", null), destFolderStr, args);
            var folder = vault.GetFolderFromPath(destFolderStr);
            if (folder == null)
            {
                // Auto-create subfolder hierarchy inside PDM vault if needed
                folder = vault.RootFolder.CreateFolderPath(destFolderStr, 0);
            }
            if (folder == null)
            {
                throw new InvalidOperationException($"目标文件夹不在 PDM 库 `{vault.Name}` 内: {destFolderStr}");
            }

            string newFileName = JsonHelper.GetString(args, "newFileName", Path.GetFileName(fullSrc));
            string finalVaultPath = Path.Combine(folder.LocalPath, newFileName);

            int fileId;
            var existing = folder.GetFile(newFileName);
            if (existing != null)
            {
                // If already in vault and source is external, copy overwrite after locking
                if (!string.Equals(fullSrc, finalVaultPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!existing.IsLocked) existing.LockFile(folder.ID, 0, 0);
                    File.Copy(fullSrc, finalVaultPath, true);
                }
                fileId = existing.ID;
            }
            else
            {
                fileId = folder.AddFile(0, fullSrc, newFileName, 0);
            }

            var addedFile = (IEdmFile5)vault.GetObject(EdmObjectType.EdmObject_File, fileId);
            addedFile.Refresh();

            if (autoCheckIn && addedFile.IsLocked)
            {
                addedFile.UnlockFile(0, comment ?? "", 0, null);
                addedFile.Refresh();
            }

            return SwModuleHelpers.Ok("pdm_add_file",
                $"文件 `{newFileName}` 已成功入库至 `{folder.LocalPath}`" + (autoCheckIn ? $" 并检入为 V{addedFile.CurrentVersion}" : "（保持检出状态）"),
                BuildFileStatusDict(addedFile, folder));
        }

        #endregion
    }
}
