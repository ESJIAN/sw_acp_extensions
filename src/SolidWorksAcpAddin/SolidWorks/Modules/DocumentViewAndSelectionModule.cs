using System;
using System.Collections.Generic;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates native SolidWorks Document Lifecycle, Window switching, Entity Selection,
    /// Display Styles (Shaded/Wireframe/HiddenLines), and native Command execution.
    /// Includes MDI child-window / GDI exhaustion protection (`visible: false`, `closeAfterSave`, `close_inactive_windows`).
    /// </summary>
    public static class DocumentViewAndSelectionModule
    {
        public const int WindowWarningThreshold = 6;

        public static bool ShouldOpenVisible(IDictionary<string, object> args)
        {
            if (args == null) return true;
            if (SwModuleHelpers.GetBoolAny(args, false, "background", "headless")) return false;
            return SwModuleHelpers.GetBoolAny(args, true, "visible");
        }

        public static bool ShouldCloseAfterSave(IDictionary<string, object> args, bool forceDefault = false)
        {
            if (args == null) return forceDefault;
            return SwModuleHelpers.GetBoolAny(args, forceDefault, "close", "closeAfterSave", "close_after_save");
        }

        public static string BuildWindowWarning(int openWindowCount, int threshold = WindowWarningThreshold)
        {
            if (openWindowCount <= threshold) return null;
            return $"当前已打开 {openWindowCount} 个 MDI 模型子窗口（超过建议阈值 {threshold}），继续批量新建/打开零件可能耗尽 GDI/OpenGL 句柄并导致卡顿或 sldExitAppResu.dll 崩溃；请使用 `save --close true`、`close_inactive_windows` 或 `--visible false`。";
        }

        public static List<string> AutoCleanupExcessPartWindows(ISldWorks swApp, string keepTitle, int threshold = WindowWarningThreshold, ICollection<string> restrictToTitles = null)
        {
            var closed = new List<string>();
            if (swApp == null) return closed;
            int count = SwModuleHelpers.GetOpenModelWindowCount(swApp);
            if (restrictToTitles == null && count <= threshold) return closed;

            var allowedSet = restrictToTitles != null
                ? new HashSet<string>(restrictToTitles, StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (var d in SwModuleHelpers.GetOpenDocumentsSafe(swApp))
            {
                string title = SwModuleHelpers.Safe(() => d.GetTitle(), "");
                if (string.IsNullOrWhiteSpace(title)) continue;
                if (!string.IsNullOrWhiteSpace(keepTitle) && string.Equals(title, keepTitle, StringComparison.OrdinalIgnoreCase)) continue;
                if (allowedSet != null && !allowedSet.Contains(title)) continue;

                // Only auto-close clean, already-saved background Part windows to avoid ever losing unsaved work.
                if (SwModuleHelpers.Safe(() => d.GetType(), 0) != (int)swDocumentTypes_e.swDocPART) continue;
                string path = SwModuleHelpers.Safe(() => d.GetPathName(), "");
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (SwModuleHelpers.Safe(() => d.GetSaveFlag(), false)) continue;

                try
                {
                    swApp.CloseDoc(title);
                    closed.Add(title);
                }
                catch { }
            }
            return closed;
        }

        public static Dictionary<string, object> DocList(ISldWorks swApp)
        {
            var list = new List<Dictionary<string, object>>();
            var active = swApp.ActiveDoc as IModelDoc2;
            string activeTitle = SwModuleHelpers.Safe(() => active?.GetTitle(), "");

            foreach (var d in SwModuleHelpers.GetOpenDocumentsSafe(swApp))
            {
                string title = SwModuleHelpers.Safe(() => d.GetTitle(), "");
                list.Add(new Dictionary<string, object>
                {
                    ["title"] = title,
                    ["path"] = SwModuleHelpers.Safe(() => d.GetPathName(), ""),
                    ["docType"] = SwModuleHelpers.DocTypeName(d.GetType()),
                    ["isDirty"] = SwModuleHelpers.Safe(() => d.GetSaveFlag(), false),
                    ["isActive"] = string.Equals(title, activeTitle, StringComparison.OrdinalIgnoreCase)
                });
            }

            int windowCount = SwModuleHelpers.GetOpenModelWindowCount(swApp);
            var data = new Dictionary<string, object>
            {
                ["activeDocument"] = activeTitle,
                ["openWindowCount"] = windowCount,
                ["documents"] = list
            };
            string warn = BuildWindowWarning(windowCount);
            if (!string.IsNullOrEmpty(warn)) data["windowWarning"] = warn;

            return SwModuleHelpers.Ok("doc_list", $"当前共打开 {list.Count} 个文档（MDI 子窗口 {windowCount}）", data);
        }

        public static Dictionary<string, object> DocNew(ISldWorks swApp, Dictionary<string, object> args)
        {
            string kind = (JsonHelper.GetString(args, "type", "part") ?? "part").Trim().ToLowerInvariant();
            string tpl;
            int docTypeInt;
            int paperSize = (int)swDwgPaperSizes_e.swDwgPaperA3size;

            switch (kind)
            {
                case "assembly":
                case "asm":
                    docTypeInt = (int)swDocumentTypes_e.swDocASSEMBLY;
                    tpl = SwModuleHelpers.ResolveDefaultTemplate(swApp, swUserPreferenceStringValue_e.swDefaultTemplateAssembly, "asmdot");
                    break;
                case "drawing":
                case "drw":
                    docTypeInt = (int)swDocumentTypes_e.swDocDRAWING;
                    tpl = SwModuleHelpers.ResolveDefaultTemplate(swApp, swUserPreferenceStringValue_e.swDefaultTemplateDrawing, "drwdot");
                    break;
                default:
                    docTypeInt = (int)swDocumentTypes_e.swDocPART;
                    tpl = SwModuleHelpers.ResolveDefaultTemplate(swApp, swUserPreferenceStringValue_e.swDefaultTemplatePart, "prtdot");
                    break;
            }

            if (string.IsNullOrWhiteSpace(tpl) || !File.Exists(tpl))
            {
                throw new InvalidOperationException($"未能找到 `{kind}` 默认模板文件: `{tpl}`。请在 SOLIDWORKS 系统选项 -> 默认模板 中检查。");
            }

            bool runVisible = ShouldOpenVisible(args);
            bool autoCleanup = SwModuleHelpers.GetBoolAny(args, true, "autoCleanupWindows", "auto_cleanup_windows");
            IModelDoc2 doc;
            if (!runVisible)
            {
                try
                {
                    swApp.DocumentVisible(false, docTypeInt);
                    doc = swApp.NewDocument(tpl, paperSize, 0.42, 0.297) as IModelDoc2;
                }
                finally
                {
                    SwModuleHelpers.RestoreDocumentVisibility(swApp);
                }
            }
            else
            {
                doc = swApp.NewDocument(tpl, paperSize, 0.42, 0.297) as IModelDoc2;
            }

            if (doc == null) throw new InvalidOperationException($"新建 `{kind}` 文档失败。");

            string title = doc.GetTitle();
            string savePath = JsonHelper.GetString(args, "savePath", null) ?? JsonHelper.GetString(args, "save_path", null);
            bool closedAfterSave = false;
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                string dir = Path.GetDirectoryName(savePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                int e = 0, w = 0;
                doc.Extension.SaveAs3(Path.GetFullPath(savePath), (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
                if (ShouldCloseAfterSave(args, false))
                {
                    swApp.CloseDoc(title);
                    closedAfterSave = true;
                }
            }

            var autoClosed = autoCleanup
                ? AutoCleanupExcessPartWindows(swApp, closedAfterSave ? "" : title, WindowWarningThreshold)
                : new List<string>();
            int windowCount = SwModuleHelpers.GetOpenModelWindowCount(swApp);

            var data = new Dictionary<string, object>
            {
                ["title"] = title,
                ["path"] = closedAfterSave ? (savePath ?? "") : (doc.GetPathName() ?? ""),
                ["docType"] = SwModuleHelpers.DocTypeName(docTypeInt),
                ["visible"] = runVisible,
                ["closed"] = closedAfterSave,
                ["openWindowCount"] = windowCount
            };
            if (autoClosed.Count > 0) data["autoClosedWindows"] = autoClosed;
            string warn = BuildWindowWarning(windowCount);
            if (!string.IsNullOrEmpty(warn)) data["windowWarning"] = warn;

            return SwModuleHelpers.Ok("doc_new", $"已新建文档 `{title}`" + (runVisible ? "" : "（后台无窗口模式）") + (closedAfterSave ? " 并已保存关闭" : ""), data);
        }

        public static Dictionary<string, object> DocOpen(ISldWorks swApp, Dictionary<string, object> args)
        {
            string path = JsonHelper.GetString(args, "path", "");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                throw new InvalidOperationException($"目标文件不存在: {path}");
            }

            bool runVisible = ShouldOpenVisible(args);
            bool autoCleanup = SwModuleHelpers.GetBoolAny(args, true, "autoCleanupWindows", "auto_cleanup_windows");
            string ext = Path.GetExtension(path).ToLowerInvariant();
            int docType;
            if (ext == ".sldasm") docType = (int)swDocumentTypes_e.swDocASSEMBLY;
            else if (ext == ".slddrw") docType = (int)swDocumentTypes_e.swDocDRAWING;
            else if (ext == ".sldprt") docType = (int)swDocumentTypes_e.swDocPART;
            else
            {
                // Non-native CAD import (STEP / IGES / Parasolid) via LoadFile4
                int importErr = 0;
                var imported = swApp.LoadFile4(path, "r", null, ref importErr) as IModelDoc2;
                if (imported == null) throw new InvalidOperationException($"导入外部 CAD 文件失败 (err={importErr}): {path}");
                int impWinCount = SwModuleHelpers.GetOpenModelWindowCount(swApp);
                var impData = new Dictionary<string, object>
                {
                    ["title"] = imported.GetTitle(),
                    ["path"] = imported.GetPathName() ?? path,
                    ["docType"] = SwModuleHelpers.DocTypeName(imported.GetType()),
                    ["openWindowCount"] = impWinCount
                };
                string impWarn = BuildWindowWarning(impWinCount);
                if (!string.IsNullOrEmpty(impWarn)) impData["windowWarning"] = impWarn;
                return SwModuleHelpers.Ok("doc_open", $"已导入并打开 `{imported.GetTitle()}`", impData);
            }

            int opts = (int)swOpenDocOptions_e.swOpenDocOptions_Silent;
            if (JsonHelper.GetBool(args, "readOnly", false)) opts |= (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly;
            string config = JsonHelper.GetString(args, "configuration", "");

            int errors = 0, warnings = 0;
            IModelDoc2 doc;
            if (!runVisible)
            {
                try
                {
                    swApp.DocumentVisible(false, docType);
                    doc = swApp.OpenDoc6(Path.GetFullPath(path), docType, opts, config ?? "", ref errors, ref warnings);
                }
                finally
                {
                    SwModuleHelpers.RestoreDocumentVisibility(swApp);
                }
            }
            else
            {
                doc = swApp.OpenDoc6(Path.GetFullPath(path), docType, opts, config ?? "", ref errors, ref warnings);
            }

            if (doc == null)
            {
                throw new InvalidOperationException($"打开文档失败 (errors={errors}, warnings={warnings}): {path}");
            }

            string title = doc.GetTitle();
            if (runVisible)
            {
                int actErr = 0;
                swApp.ActivateDoc3(title, true, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr);
            }

            var autoClosed = autoCleanup
                ? AutoCleanupExcessPartWindows(swApp, title, WindowWarningThreshold)
                : new List<string>();
            int windowCount = SwModuleHelpers.GetOpenModelWindowCount(swApp);

            var data = new Dictionary<string, object>
            {
                ["title"] = title,
                ["path"] = doc.GetPathName(),
                ["docType"] = SwModuleHelpers.DocTypeName(doc.GetType()),
                ["visible"] = runVisible,
                ["openWindowCount"] = windowCount
            };
            if (autoClosed.Count > 0) data["autoClosedWindows"] = autoClosed;
            string warn = BuildWindowWarning(windowCount);
            if (!string.IsNullOrEmpty(warn)) data["windowWarning"] = warn;

            return SwModuleHelpers.Ok("doc_open", $"已打开文档 `{title}`" + (runVisible ? "" : "（后台无窗口模式）"), data);
        }

        public static Dictionary<string, object> DocActivateOrClose(ISldWorks swApp, string mode, Dictionary<string, object> args)
        {
            string name = JsonHelper.GetString(args, "title", null) ?? JsonHelper.GetString(args, "name", null);
            if (string.IsNullOrWhiteSpace(name))
            {
                var cur = swApp.ActiveDoc as IModelDoc2;
                name = cur?.GetTitle();
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException("请指定目标文档标题或文件名。");
            }

            if (mode == "close")
            {
                swApp.CloseDoc(name);
                return SwModuleHelpers.Ok("doc_close", $"已关闭文档 `{name}`", new Dictionary<string, object>
                {
                    ["closed"] = name,
                    ["openWindowCount"] = SwModuleHelpers.GetOpenModelWindowCount(swApp)
                });
            }

            int err = 0;
            swApp.ActivateDoc3(name, true, (int)swRebuildOnActivation_e.swUserDecision, ref err);
            if (err != 0) throw new InvalidOperationException($"激活文档 `{name}` 失败 (err={err})。");
            return SwModuleHelpers.Ok("doc_activate", $"已切换至文档 `{name}`", new Dictionary<string, object> { ["activeDocument"] = name });
        }

        public static Dictionary<string, object> DocSave(IModelDoc2 doc, Dictionary<string, object> args)
        {
            return DocSave(null, doc, args, false);
        }

        public static Dictionary<string, object> DocSave(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args, bool forceCloseDefault = false)
        {
            string saveAsPath = JsonHelper.GetString(args, "saveAsPath", null) ?? JsonHelper.GetString(args, "path", null);
            string docTitle = SwModuleHelpers.Safe(() => doc.GetTitle(), "");
            bool closeAfterSave = ShouldCloseAfterSave(args, forceCloseDefault);
            int e = 0, w = 0;
            string savedPath;

            if (!string.IsNullOrWhiteSpace(saveAsPath))
            {
                string dir = Path.GetDirectoryName(saveAsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                bool copy = JsonHelper.GetBool(args, "saveAsCopy", false);
                int opts = (int)swSaveAsOptions_e.swSaveAsOptions_Silent | (copy ? (int)swSaveAsOptions_e.swSaveAsOptions_Copy : 0);
                bool ok = doc.Extension.SaveAs3(Path.GetFullPath(saveAsPath), (int)swSaveAsVersion_e.swSaveAsCurrentVersion, opts, null, null, ref e, ref w);
                if (!ok) throw new InvalidOperationException($"另存文档失败 (errors={e}, warnings={w})");
                savedPath = saveAsPath;
                docTitle = SwModuleHelpers.Safe(() => doc.GetTitle(), docTitle);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(doc.GetPathName()))
                {
                    throw new InvalidOperationException("当前文档尚未保存过路径，请传入 saveAsPath 指定保存位置。");
                }

                bool saved = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
                if (!saved) throw new InvalidOperationException($"保存文档失败 (errors={e}, warnings={w})");
                savedPath = doc.GetPathName();
            }

            bool closed = false;
            if (closeAfterSave && swApp != null && !string.IsNullOrWhiteSpace(docTitle))
            {
                swApp.CloseDoc(docTitle);
                closed = true;
            }

            var data = new Dictionary<string, object>
            {
                ["path"] = savedPath,
                ["closed"] = closed
            };
            if (closed)
            {
                data["closedTitle"] = docTitle;
                data["openWindowCount"] = SwModuleHelpers.GetOpenModelWindowCount(swApp);
            }

            string msg = closed ? $"已保存并关闭子窗口: {savedPath}" : $"文档已保存: {savedPath}";
            return SwModuleHelpers.Ok(forceCloseDefault ? "save_and_close" : "doc_save", msg, data);
        }

        public static Dictionary<string, object> CloseInactiveWindows(ISldWorks swApp, Dictionary<string, object> args)
        {
            if (swApp == null) throw new InvalidOperationException("SOLIDWORKS 实例未连接。");

            bool saveDirty = SwModuleHelpers.GetBoolAny(args, false, "saveDirty", "save_dirty");
            bool keepActive = SwModuleHelpers.GetBoolAny(args, true, "keepActive", "keep_active");
            string keepTitle = JsonHelper.GetString(args, "keepTitle", null) ?? JsonHelper.GetString(args, "keep", null);
            if (keepActive && string.IsNullOrWhiteSpace(keepTitle))
            {
                var active = swApp.ActiveDoc as IModelDoc2;
                keepTitle = SwModuleHelpers.Safe(() => active?.GetTitle(), "");
            }

            int beforeCount = SwModuleHelpers.GetOpenModelWindowCount(swApp);
            var closed = new List<string>();
            var saved = new List<string>();
            var skippedDirty = new List<string>();
            var failed = new List<string>();

            foreach (var d in SwModuleHelpers.GetOpenDocumentsSafe(swApp))
            {
                string title = SwModuleHelpers.Safe(() => d.GetTitle(), "");
                if (string.IsNullOrWhiteSpace(title)) continue;
                if (!string.IsNullOrWhiteSpace(keepTitle) && string.Equals(title, keepTitle, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isDirty = SwModuleHelpers.Safe(() => d.GetSaveFlag(), false);
                string docPath = SwModuleHelpers.Safe(() => d.GetPathName(), "");

                if (isDirty)
                {
                    if (!saveDirty || string.IsNullOrWhiteSpace(docPath))
                    {
                        skippedDirty.Add(title);
                        continue;
                    }
                    try
                    {
                        int e = 0, w = 0;
                        bool ok = d.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
                        if (!ok)
                        {
                            skippedDirty.Add($"{title} (保存失败 e={e})");
                            continue;
                        }
                        saved.Add(title);
                    }
                    catch (Exception ex)
                    {
                        skippedDirty.Add($"{title} ({ex.Message})");
                        continue;
                    }
                }

                try
                {
                    swApp.CloseDoc(title);
                    closed.Add(title);
                }
                catch (Exception ex)
                {
                    failed.Add($"{title} ({ex.Message})");
                }
            }

            int afterCount = SwModuleHelpers.GetOpenModelWindowCount(swApp);
            var data = new Dictionary<string, object>
            {
                ["keptDocument"] = keepTitle ?? "",
                ["openWindowCountBefore"] = beforeCount,
                ["openWindowCountAfter"] = afterCount,
                ["closedCount"] = closed.Count,
                ["closed"] = closed,
                ["saved"] = saved,
                ["skippedDirty"] = skippedDirty,
                ["failed"] = failed
            };
            string warn = BuildWindowWarning(afterCount);
            if (!string.IsNullOrEmpty(warn)) data["windowWarning"] = warn;

            return SwModuleHelpers.Ok("close_inactive_windows", $"已关闭 {closed.Count} 个非活动子窗口（剩余 {afterCount} 个窗口，跳过未保存 {skippedDirty.Count} 个）", data);
        }

        public static Dictionary<string, object> SelectEntity(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (JsonHelper.GetBool(args, "clear", false))
            {
                doc.ClearSelection2(true);
                return SwModuleHelpers.Ok("select_entity", "已清空当前选择集", new Dictionary<string, object> { ["selectedCount"] = 0 });
            }

            bool append = JsonHelper.GetBool(args, "append", false);
            int mark = JsonHelper.GetInt(args, "mark", 0);
            string persistRef = JsonHelper.GetString(args, "persistRef", null);

            if (!string.IsNullOrWhiteSpace(persistRef))
            {
                byte[] pid = Convert.FromBase64String(persistRef);
                object obj = doc.Extension.GetObjectByPersistReference3(pid, out int err);
                if (obj == null || err != 0) throw new InvalidOperationException("通过 persistRef 反查实体失败。");
                if (!append) doc.ClearSelection2(true);

                bool ok = false;
                if (obj is IEntity ent) ok = ent.Select4(append, null);
                else if (obj is IFeature ft) ok = SwModuleHelpers.SelectFeatureWithMark(doc, ft, "BODYFEATURE", append, mark);
                else if (obj is IComponent2 cp) ok = cp.Select4(append, null, false);

                return SwModuleHelpers.Ok("select_entity", ok ? "已通过持久引用选中目标" : "选中失败", new Dictionary<string, object> { ["selected"] = ok });
            }

            string name = JsonHelper.GetString(args, "name", "");
            string type = (JsonHelper.GetString(args, "type", "") ?? "").Trim().ToUpperInvariant();
            double xM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "xMm", 0));
            double yM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "yMm", 0));
            double zM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "zMm", 0));

            if (type == "PLANE" || name == "front" || name == "top" || name == "right")
            {
                bool planeOk = SwModuleHelpers.SelectPlaneOrFace(doc, name, append, mark);
                if (planeOk) return SwModuleHelpers.Ok("select_entity", $"已选中基准面 `{name}`", new Dictionary<string, object> { ["selected"] = true });
            }

            if (!append) doc.ClearSelection2(true);

            // Try feature lookup if type not restricted to geometric sub-entities
            if (!string.IsNullOrEmpty(name) && (string.IsNullOrEmpty(type) || type == "FEATURE" || type == "BODYFEATURE" || type == "SKETCH"))
            {
                var feat = SwModuleHelpers.FindFeature(doc, name);
                if (feat != null && SwModuleHelpers.SelectFeatureWithMark(doc, feat, string.IsNullOrEmpty(type) ? "BODYFEATURE" : type, append, mark))
                {
                    return SwModuleHelpers.Ok("select_entity", $"已选中特征 `{feat.Name}`", new Dictionary<string, object> { ["selected"] = true });
                }
            }

            bool byIdOk = doc.Extension.SelectByID2(name, type, xM, yM, zM, append, mark, null, 0);
            if (!byIdOk)
            {
                throw new InvalidOperationException($"未能选中目标 (name='{name}', type='{type}', xyz=[{xM * 1000},{yM * 1000},{zM * 1000}]mm)。");
            }

            return SwModuleHelpers.Ok("select_entity", $"已选中 `{name}` ({type})", new Dictionary<string, object> { ["selected"] = true });
        }

        public static Dictionary<string, object> SetDisplayStyle(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string style = (JsonHelper.GetString(args, "style", "shaded_with_edges") ?? "shaded_with_edges").Trim().ToLowerInvariant();
            switch (style)
            {
                case "wireframe": doc.ViewDisplayWireframe(); break;
                case "hidden_greyed":
                case "hidden_lines_visible": doc.ViewDisplayHiddengreyed(); break;
                case "hidden_removed":
                case "hidden_lines_removed": doc.ViewDisplayHiddenremoved(); break;
                case "shaded": doc.ViewDisplayShaded(); break;
                default:
                    doc.ViewDisplayShaded();
                    if (doc.ActiveView is IModelView mv)
                    {
                        mv.DisplayMode = (int)swViewDisplayMode_e.swViewDisplayMode_ShadedWithEdges;
                    }
                    break;
            }

            if (JsonHelper.GetBool(args, "zoomToFit", false))
            {
                doc.ViewZoomtofit2();
            }

            return SwModuleHelpers.Ok("display_style", $"已切换显示样式为 `{style}`", new Dictionary<string, object> { ["style"] = style });
        }
    }
}
