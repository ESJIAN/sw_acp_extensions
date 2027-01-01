using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks
{
    /// <summary>
    /// Thread-safe SolidWorks selection inspector and live selection listener.
    /// Extracts Features (including absorbed sketch sub-feature dimensions), Faces, Edges,
    /// Vertices, Sketches, Dimensions, and Assembly Components into structured ACP context.
    /// </summary>
    public sealed class SelectionContextExtractor : IDisposable
    {
        private readonly ISldWorks _swApp;
        private Control _uiInvoker;
        private SldWorks _swEventsSource;
        private ModelDoc2 _hookedDoc;
        private int _hookedDocType;

        public event Action SelectionChanged;
        public event Action ActiveDocumentChanged;

        public SelectionContextExtractor(ISldWorks swApp)
        {
            _swApp = swApp;
        }

        public void SetUiInvoker(Control invoker)
        {
            _uiInvoker = invoker;
        }

        public void AttachLiveEvents()
        {
            if (_swApp == null) return;
            try
            {
                _swEventsSource = _swApp as SldWorks;
                if (_swEventsSource != null)
                {
                    _swEventsSource.ActiveModelDocChangeNotify += OnActiveModelDocChangeNotify;
                    _swEventsSource.FileOpenPostNotify += OnFileOpenPostNotify;
                }
                RehookActiveDocumentEvents();
            }
            catch
            {
                // Ignore event hook failure in headless/mock scenarios
            }
        }

        public void DetachLiveEvents()
        {
            UnhookCurrentDocumentEvents();
            if (_swEventsSource != null)
            {
                try
                {
                    _swEventsSource.ActiveModelDocChangeNotify -= OnActiveModelDocChangeNotify;
                    _swEventsSource.FileOpenPostNotify -= OnFileOpenPostNotify;
                }
                catch { }
                _swEventsSource = null;
            }
        }

        private int OnFileOpenPostNotify(string fileName)
        {
            RehookActiveDocumentEvents();
            ActiveDocumentChanged?.Invoke();
            SelectionChanged?.Invoke();
            return 0;
        }

        private int OnActiveModelDocChangeNotify()
        {
            RehookActiveDocumentEvents();
            ActiveDocumentChanged?.Invoke();
            SelectionChanged?.Invoke();
            return 0;
        }

        private void RehookActiveDocumentEvents()
        {
            UnhookCurrentDocumentEvents();
            if (_swApp == null) return;

            var activeDoc = _swApp.ActiveDoc as ModelDoc2;
            if (activeDoc == null) return;

            _hookedDoc = activeDoc;
            _hookedDocType = activeDoc.GetType();

            try
            {
                if (_hookedDocType == (int)swDocumentTypes_e.swDocPART && activeDoc is PartDoc part)
                {
                    part.NewSelectionNotify += OnDocSelectionChanged;
                    part.ClearSelectionsNotify += OnDocSelectionChanged;
                }
                else if (_hookedDocType == (int)swDocumentTypes_e.swDocASSEMBLY && activeDoc is AssemblyDoc assy)
                {
                    assy.NewSelectionNotify += OnDocSelectionChanged;
                    assy.ClearSelectionsNotify += OnDocSelectionChanged;
                }
                else if (_hookedDocType == (int)swDocumentTypes_e.swDocDRAWING && activeDoc is DrawingDoc drw)
                {
                    drw.NewSelectionNotify += OnDocSelectionChanged;
                    drw.ClearSelectionsNotify += OnDocSelectionChanged;
                }
            }
            catch
            {
                // Ignore COM event hook issues
            }
        }

        private void UnhookCurrentDocumentEvents()
        {
            if (_hookedDoc == null) return;
            try
            {
                if (_hookedDocType == (int)swDocumentTypes_e.swDocPART && _hookedDoc is PartDoc part)
                {
                    part.NewSelectionNotify -= OnDocSelectionChanged;
                    part.ClearSelectionsNotify -= OnDocSelectionChanged;
                }
                else if (_hookedDocType == (int)swDocumentTypes_e.swDocASSEMBLY && _hookedDoc is AssemblyDoc assy)
                {
                    assy.NewSelectionNotify -= OnDocSelectionChanged;
                    assy.ClearSelectionsNotify -= OnDocSelectionChanged;
                }
                else if (_hookedDocType == (int)swDocumentTypes_e.swDocDRAWING && _hookedDoc is DrawingDoc drw)
                {
                    drw.NewSelectionNotify -= OnDocSelectionChanged;
                    drw.ClearSelectionsNotify -= OnDocSelectionChanged;
                }
            }
            catch { }
            finally
            {
                _hookedDoc = null;
                _hookedDocType = 0;
            }
        }

        private int OnDocSelectionChanged()
        {
            SelectionChanged?.Invoke();
            return 0;
        }

        public string GetActiveDocumentDirectory()
        {
            return ExecuteOnUiThread(() =>
            {
                var doc = _swApp?.ActiveDoc as IModelDoc2;
                if (doc == null) return null;
                string path = doc.GetPathName();
                if (string.IsNullOrWhiteSpace(path)) return null;
                return System.IO.Path.GetDirectoryName(path);
            });
        }

        public SelectionContextSnapshot CaptureCurrentSelection(int maxItems = 25)
        {
            return ExecuteOnUiThread(() => CaptureCurrentSelectionInternal(maxItems));
        }

        public bool ReselectByPersistReference(string base64PersistRef)
        {
            if (string.IsNullOrWhiteSpace(base64PersistRef)) return false;
            return ExecuteOnUiThread(() =>
            {
                var doc = _swApp?.ActiveDoc as IModelDoc2;
                if (doc?.Extension == null) return false;
                try
                {
                    byte[] pid = Convert.FromBase64String(base64PersistRef);
                    object target = doc.Extension.GetObjectByPersistReference3(pid, out int err);
                    if (target == null || err != 0) return false;

                    doc.ClearSelection2(true);
                    bool selected = false;
                    if (target is IEntity entity)
                    {
                        selected = entity.Select4(false, null);
                    }
                    else if (target is IFeature feat)
                    {
                        selected = feat.Select2(false, 0);
                    }
                    else if (target is IComponent2 comp)
                    {
                        selected = comp.Select4(false, null, false);
                    }

                    if (selected)
                    {
                        FrameCurrentSelectionInViewport(doc, true);
                    }
                    return selected;
                }
                catch
                {
                    return false;
                }
            });
        }

        /// <summary>
        /// Intelligently resolves an inline entity token clicked in the chat stream
        /// (e.g., `Par_motor_gripper-1`, `Base_motor_gripper`, `Support_pin_slider_gripper-1/2`,
        /// `SG90 - Micro Servo 9g`, `Axis_4.2mm`, `凸台-拉伸1`, `D1@草图1`), selects the matching
        /// component(s)/feature(s)/dimension in SOLIDWORKS (across all nested subassembly levels),
        /// and frames them in the 3D viewport.
        /// </summary>
        public bool LocateEntityByToken(string rawToken, bool zoomToSelection, out string matchedSummary)
        {
            string summaryOut = "";
            bool ok = ExecuteOnUiThread(() => LocateEntityByTokenInternal(rawToken, zoomToSelection, out summaryOut));
            matchedSummary = summaryOut;
            return ok;
        }

        private bool LocateEntityByTokenInternal(string rawToken, bool zoomToSelection, out string matchedSummary)
        {
            matchedSummary = "";
            if (string.IsNullOrWhiteSpace(rawToken) || _swApp == null) return false;

            var doc = _swApp.ActiveDoc as IModelDoc2;
            if (doc == null) return false;

            List<string> targetTokens = ExpandCandidateTokens(rawToken);
            if (targetTokens.Count == 0) return false;

            doc.ClearSelection2(true);
            var matchedLabels = new List<string>();
            bool append = false;

            int docType = doc.GetType();
            object[] allAssyComps = null;
            if (docType == (int)swDocumentTypes_e.swDocASSEMBLY && doc is IAssemblyDoc assy)
            {
                allAssyComps = SafeCall(() => assy.GetComponents(false) as object[], null);
            }

            foreach (string token in targetTokens)
            {
                if (TrySelectSingleToken(doc, docType, allAssyComps, token, append, out List<string> labelsForToken))
                {
                    foreach (string lbl in labelsForToken)
                    {
                        if (!matchedLabels.Contains(lbl)) matchedLabels.Add(lbl);
                    }
                    append = true;
                }
            }

            if (matchedLabels.Count == 0)
            {
                return false;
            }

            FrameCurrentSelectionInViewport(doc, zoomToSelection);
            matchedSummary = matchedLabels.Count <= 3
                ? string.Join(", ", matchedLabels)
                : $"{matchedLabels[0]} 等 {matchedLabels.Count} 项";
            return true;
        }

        private static List<string> ExpandCandidateTokens(string raw)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            string cleaned = raw.Trim().Trim('`', '"', '\'', '“', '”', '‘', '’', '(', ')', '（', '）', '[', ']', '【', '】');
            if (string.IsNullOrWhiteSpace(cleaned)) return result;

            // Strip CAD file extensions if user/AI wrote `车体.SLDASM` or `支架.SLDPRT`
            cleaned = Regex.Replace(cleaned, @"\.(sldprt|sldasm|slddrw)$", "", RegexOptions.IgnoreCase).Trim();
            if (string.IsNullOrWhiteSpace(cleaned)) return result;

            // Expand multi-instance slash shorthand like `Support_pin_slider_gripper-1/2` or `Bolt-1/2/3`
            var multiMatch = Regex.Match(cleaned, @"^(.+)-(\d+)((?:/\d+)+)$");
            if (multiMatch.Success)
            {
                string prefix = multiMatch.Groups[1].Value;
                string firstIdx = multiMatch.Groups[2].Value;
                result.Add($"{prefix}-{firstIdx}");
                string[] extraIndices = multiMatch.Groups[3].Value.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string idx in extraIndices)
                {
                    result.Add($"{prefix}-{idx}");
                }
                return result;
            }

            result.Add(cleaned);
            return result;
        }

        private static bool TrySelectSingleToken(
            IModelDoc2 doc,
            int docType,
            object[] allAssyComps,
            string token,
            bool append,
            out List<string> selectedLabels)
        {
            selectedLabels = new List<string>();
            if (string.IsNullOrWhiteSpace(token)) return false;

            // 1. In Assembly: score all components (supports arbitrarily deep nested subassemblies!)
            int bestCompScore = 0;
            var bestComps = new List<IComponent2>();
            var bestCompNames = new List<string>();

            if (allAssyComps != null && allAssyComps.Length > 0)
            {
                foreach (object co in allAssyComps)
                {
                    if (!(co is IComponent2 comp)) continue;
                    bool isSuppressed = SafeCall(() => comp.IsSuppressed(), false);
                    string fullName = SafeCall(() => comp.Name2, "") ?? "";
                    if (string.IsNullOrEmpty(fullName)) continue;

                    int slashIdx = fullName.LastIndexOf('/');
                    string leafInst = slashIdx >= 0 ? fullName.Substring(slashIdx + 1) : fullName;
                    string leafBase = Regex.Replace(leafInst, @"-\d+$", "");
                    string refPath = SafeCall(() => comp.GetPathName(), "") ?? "";
                    string fileStem = string.IsNullOrEmpty(refPath) ? "" : Path.GetFileNameWithoutExtension(refPath);

                    int score = 0;
                    if (string.Equals(fullName, token, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leafInst, token, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 100;
                    }
                    else if (string.Equals(leafBase, token, StringComparison.OrdinalIgnoreCase) ||
                             (!string.IsNullOrEmpty(fileStem) && string.Equals(fileStem, token, StringComparison.OrdinalIgnoreCase)))
                    {
                        score = 92;
                    }
                    else if (token.Length >= 3 &&
                             (leafBase.StartsWith(token, StringComparison.OrdinalIgnoreCase) ||
                              (!string.IsNullOrEmpty(fileStem) && fileStem.StartsWith(token, StringComparison.OrdinalIgnoreCase))))
                    {
                        score = 76;
                    }
                    else if (token.Length >= 4 &&
                             (leafInst.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0 ||
                              (!string.IsNullOrEmpty(fileStem) && fileStem.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        score = 62;
                    }

                    if (score > 0 && isSuppressed) score -= 5;

                    if (score > bestCompScore)
                    {
                        bestCompScore = score;
                        bestComps.Clear();
                        bestCompNames.Clear();
                        bestComps.Add(comp);
                        bestCompNames.Add(leafInst);
                    }
                    else if (score > 0 && score == bestCompScore && bestComps.Count < 12)
                    {
                        bestComps.Add(comp);
                        bestCompNames.Add(leafInst);
                    }
                }
            }

            if (bestCompScore >= 90)
            {
                bool curAppend = append;
                for (int i = 0; i < bestComps.Count; i++)
                {
                    if (SafeCall(() => bestComps[i].Select4(curAppend, null, false), false))
                    {
                        selectedLabels.Add(bestCompNames[i]);
                        curAppend = true;
                    }
                }
                if (selectedLabels.Count > 0) return true;
            }

            // 2. Search top-level FeatureManager tree (including absorbed sketches, planes, axes, mates)
            if (TrySelectMatchingFeatureInTree(doc.FirstFeature() as IFeature, token, exactOnly: true, append: append, out string exactFeatName))
            {
                selectedLabels.Add(exactFeatName);
                return true;
            }

            // 3. In Assembly: search proxy features inside components (e.g. `Axis_4.2mm`, `销轴基准轴`, sub-sketches)
            if (allAssyComps != null && allAssyComps.Length > 0)
            {
                int scannedFeatures = 0;
                foreach (object co in allAssyComps)
                {
                    if (!(co is IComponent2 comp) || SafeCall(() => comp.IsSuppressed(), false)) continue;
                    var cFeat = SafeCall(() => comp.FirstFeature() as IFeature, null);
                    while (cFeat != null && scannedFeatures < 5000)
                    {
                        scannedFeatures++;
                        string fName = SafeCall(() => cFeat.Name, "") ?? "";
                        if (string.Equals(fName, token, StringComparison.OrdinalIgnoreCase))
                        {
                            if (SafeCall(() => cFeat.Select2(append, 0), false))
                            {
                                string cLeaf = SafeCall(() => comp.Name2, "");
                                int sl = cLeaf.LastIndexOf('/');
                                if (sl >= 0) cLeaf = cLeaf.Substring(sl + 1);
                                selectedLabels.Add(string.IsNullOrEmpty(cLeaf) ? fName : $"{cLeaf}/{fName}");
                                return true;
                            }
                        }
                        cFeat = SafeCall(() => cFeat.GetNextFeature() as IFeature, null);
                    }
                    if (scannedFeatures >= 5000) break;
                }
            }

            // 4. Direct SelectByID2 for Dimensions (`D1@草图1`), Drawing Views, Sheets, Named entities
            if (doc.Extension != null)
            {
                string[] typesToTry = token.Contains("@")
                    ? new[] { "DIMENSION", "", "COMPONENT", "BODYFEATURE", "SKETCH", "PLANE", "AXIS" }
                    : new[] { "", "BODYFEATURE", "SKETCH", "PLANE", "AXIS", "COORDSYS", "DIMENSION", "DRAWINGVIEW", "SHEET", "SOLIDBODY" };

                foreach (string swType in typesToTry)
                {
                    if (SafeCall(() => doc.Extension.SelectByID2(token, swType, 0, 0, 0, append, 0, null, 0), false))
                    {
                        selectedLabels.Add(token);
                        return true;
                    }
                }
            }

            // 5. Prefix / Substring fuzzy matches on Components (e.g. `SG90` -> `SG90 - Micro Servo 9g-1`) or Features
            if (bestCompScore >= 60 && bestComps.Count > 0)
            {
                bool curAppend = append;
                for (int i = 0; i < bestComps.Count; i++)
                {
                    if (SafeCall(() => bestComps[i].Select4(curAppend, null, false), false))
                    {
                        selectedLabels.Add(bestCompNames[i]);
                        curAppend = true;
                    }
                }
                if (selectedLabels.Count > 0) return true;
            }

            if (token.Length >= 3 &&
                TrySelectMatchingFeatureInTree(doc.FirstFeature() as IFeature, token, exactOnly: false, append: append, out string fuzzyFeatName))
            {
                selectedLabels.Add(fuzzyFeatName);
                return true;
            }

            return false;
        }

        private static bool TrySelectMatchingFeatureInTree(
            IFeature firstFeat,
            string token,
            bool exactOnly,
            bool append,
            out string matchedName)
        {
            matchedName = "";
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IFeature feat = firstFeat;
            int guard = 0;

            while (feat != null && guard++ < 2500)
            {
                string name = SafeCall(() => feat.Name, "") ?? "";
                if (!string.IsNullOrEmpty(name) && visited.Add(name))
                {
                    bool isMatch = exactOnly
                        ? string.Equals(name, token, StringComparison.OrdinalIgnoreCase)
                        : (name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);

                    if (isMatch && SafeCall(() => feat.Select2(append, 0), false))
                    {
                        matchedName = name;
                        return true;
                    }
                }

                // Check absorbed sub-features (sketches, axes, etc.)
                var sub = SafeCall(() => feat.GetFirstSubFeature() as IFeature, null);
                int subGuard = 0;
                while (sub != null && subGuard++ < 50)
                {
                    string subName = SafeCall(() => sub.Name, "") ?? "";
                    if (!string.IsNullOrEmpty(subName) && visited.Add(name + "/" + subName))
                    {
                        bool subMatch = exactOnly
                            ? string.Equals(subName, token, StringComparison.OrdinalIgnoreCase)
                            : (subName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);

                        if (subMatch && SafeCall(() => sub.Select2(append, 0), false))
                        {
                            matchedName = subName;
                            return true;
                        }
                    }
                    sub = SafeCall(() => sub.GetNextSubFeature() as IFeature, null);
                }

                feat = SafeCall(() => feat.GetNextFeature() as IFeature, null);
            }

            return false;
        }

        private static void FrameCurrentSelectionInViewport(IModelDoc2 doc, bool zoomToSelection)
        {
            if (doc == null) return;
            try
            {
                if (zoomToSelection && doc.GetType() != (int)swDocumentTypes_e.swDocDRAWING)
                {
                    doc.ViewZoomToSelection();
                    // Zoom out slightly (0.76x) so the selected component/feature is centered with surrounding assembly context visible
                    if (doc.ActiveView is IModelView mv)
                    {
                        mv.ZoomByFactor(0.76);
                    }
                }
                doc.GraphicsRedraw2();
            }
            catch { }
        }

        private T ExecuteOnUiThread<T>(Func<T> func)
        {
            if (_uiInvoker != null && _uiInvoker.IsHandleCreated && _uiInvoker.InvokeRequired)
            {
                return (T)_uiInvoker.Invoke(func);
            }
            return func();
        }

        public SelectionContextSnapshot CaptureDocumentIdentity()
        {
            return ExecuteOnUiThread(() => CaptureCurrentSelectionInternal(0, identityOnly: true));
        }

        public SelectionContextSnapshot CaptureAutomaticSelection()
        {
            return ExecuteOnUiThread(() => CaptureCurrentSelectionInternal(25, automatic: true));
        }

        private SelectionContextSnapshot CaptureCurrentSelectionInternal(int maxItems, bool identityOnly = false, bool automatic = false)
        {
            var snapshot = new SelectionContextSnapshot
            {
                capturedAt = DateTime.Now.ToString("o"),
                documentType = "None",
                documentTitle = "",
                documentPath = "",
                activeConfiguration = ""
            };

            if (_swApp == null) return snapshot;
            var doc = _swApp.ActiveDoc as IModelDoc2;
            if (doc == null) return snapshot;

            snapshot.documentTitle = SafeCall(() => doc.GetTitle(), "");
            snapshot.documentPath = SafeCall(() => doc.GetPathName(), "");
            if (identityOnly) return snapshot;
            snapshot.documentType = FormatDocumentType(SafeCall(() => doc.GetType(), 0));
            snapshot.activeConfiguration = SafeCall(() => (doc.ConfigurationManager?.ActiveConfiguration)?.Name, "");

            var selMgr = doc.SelectionManager as ISelectionMgr;
            if (selMgr == null) return snapshot;

            int count = SafeCall(() => selMgr.GetSelectedObjectCount2(-1), 0);
            int limit = Math.Min(count, Math.Max(1, maxItems));

            for (int i = 1; i <= limit; i++)
            {
                int idx = i;
                int rawType = SafeCall(() => selMgr.GetSelectedObjectType3(idx, -1), 0);
                swSelectType_e selType = (swSelectType_e)rawType;
                object obj = SafeCall(() => selMgr.GetSelectedObject6(idx, -1), null);
                var comp = SafeCall(() => selMgr.GetSelectedObjectsComponent4(idx, -1) as IComponent2, null);

                var item = ExtractEntityDetails(doc, idx, selType, obj, comp, automatic && idx > 4);
                if (item != null)
                {
                    snapshot.items.Add(item);
                }
            }

            // IMeasure operates on the whole selection, not just the displayed items.
            if (count > 0 && (!automatic || count <= 4))
            {
                PopulateNativeMeasureSummary(doc, count, snapshot.measurement);
            }

            return snapshot;
        }

        private static void PopulateNativeMeasureSummary(IModelDoc2 doc, int selectedCount, Dictionary<string, object> target)
        {
            try
            {
                var measure = doc.Extension?.CreateMeasure() as IMeasure;
                if (measure == null) return;
                if (!measure.Calculate(null)) return;

                if (measure.Diameter > 0) target["diameterMm"] = Math.Round(measure.Diameter * 1000.0, 4);
                if (measure.Radius > 0) target["radiusMm"] = Math.Round(measure.Radius * 1000.0, 4);
                if (measure.Length > 0) target["lengthMm"] = Math.Round(measure.Length * 1000.0, 4);
                if (measure.ArcLength > 0) target["arcLengthMm"] = Math.Round(measure.ArcLength * 1000.0, 4);
                if (measure.ChordLength > 0) target["chordLengthMm"] = Math.Round(measure.ChordLength * 1000.0, 4);
                if (measure.Perimeter > 0) target["perimeterMm"] = Math.Round(measure.Perimeter * 1000.0, 4);
                if (measure.Area > 0) target["areaMm2"] = Math.Round(measure.Area * 1e6, 4);
                if (measure.TotalLength > 0 && selectedCount > 1) target["totalLengthMm"] = Math.Round(measure.TotalLength * 1000.0, 4);
                if (measure.TotalArea > 0 && selectedCount > 1) target["totalAreaMm2"] = Math.Round(measure.TotalArea * 1e6, 4);

                if (selectedCount >= 2)
                {
                    if (measure.Distance >= 0) target["distanceMm"] = Math.Round(measure.Distance * 1000.0, 4);
                    if (measure.NormalDistance >= 0) target["normalDistanceMm"] = Math.Round(measure.NormalDistance * 1000.0, 4);
                    if (measure.CenterDistance >= 0) target["centerDistanceMm"] = Math.Round(measure.CenterDistance * 1000.0, 4);
                    if (measure.Distance >= 0 || measure.CenterDistance >= 0)
                    {
                        target["deltaMm"] = new Dictionary<string, object>
                        {
                            ["dx"] = Math.Round(measure.DeltaX * 1000.0, 4),
                            ["dy"] = Math.Round(measure.DeltaY * 1000.0, 4),
                            ["dz"] = Math.Round(measure.DeltaZ * 1000.0, 4)
                        };
                    }
                    if (measure.Angle >= 0) target["angleDeg"] = Math.Round(measure.Angle * (180.0 / Math.PI), 4);
                    if (measure.IsParallel) target["relation"] = "Parallel";
                    else if (measure.IsPerpendicular) target["relation"] = "Perpendicular";
                    else if (measure.IsIntersect) target["relation"] = "Intersecting";
                }
            }
            catch
            {
                // Ignore if current selection type does not support IMeasure
            }
        }

        private static Dictionary<string, object> BuildBoundingBoxSummaryMm(double[] box)
        {
            if (box == null || box.Length < 6) return null;
            double minX = box[0] * 1000.0, minY = box[1] * 1000.0, minZ = box[2] * 1000.0;
            double maxX = box[3] * 1000.0, maxY = box[4] * 1000.0, maxZ = box[5] * 1000.0;
            double dx = Math.Abs(maxX - minX);
            double dy = Math.Abs(maxY - minY);
            double dz = Math.Abs(maxZ - minZ);
            if (dx > 1e8 || dy > 1e8 || dz > 1e8) return null;

            return new Dictionary<string, object>
            {
                ["sizeMm"] = new Dictionary<string, object>
                {
                    ["dx"] = Math.Round(dx, 4),
                    ["dy"] = Math.Round(dy, 4),
                    ["dz"] = Math.Round(dz, 4)
                },
                ["minMm"] = new[] { Math.Round(minX, 3), Math.Round(minY, 3), Math.Round(minZ, 3) },
                ["maxMm"] = new[] { Math.Round(maxX, 3), Math.Round(maxY, 3), Math.Round(maxZ, 3) }
            };
        }

        private SelectedEntityItem ExtractEntityDetails(
            IModelDoc2 doc,
            int index,
            swSelectType_e selType,
            object obj,
            IComponent2 owningComp,
            bool lightweight)
        {
            if (obj == null) return null;

            var item = new SelectedEntityItem
            {
                index = index,
                swSelectType = selType.ToString(),
                componentName = SafeCall(() => owningComp?.Name2, null),
                persistReferenceBase64 = TryGetPersistReferenceBase64(doc, obj)
            };

            // 1. Feature / Sketch / Plane / Axis / Mate / Folder
            if (obj is IFeature feature)
            {
                PopulateFeatureItem(item, feature, lightweight);
                return item;
            }

            // 2. Face
            if (obj is IFace2 face)
            {
                PopulateFaceItem(item, face, index, lightweight);
                return item;
            }

            // 3. Edge
            if (obj is IEdge edge)
            {
                PopulateEdgeItem(item, edge, index, lightweight);
                return item;
            }

            // 4. Vertex
            if (obj is IVertex vertex)
            {
                PopulateVertexItem(item, vertex, index);
                return item;
            }

            // 5. Assembly Component
            if (obj is IComponent2 component)
            {
                PopulateComponentItem(item, component, lightweight);
                return item;
            }

            // 6. Display Dimension
            if (obj is IDisplayDimension dispDim)
            {
                item.kind = "Dimension";
                var dim = SafeCall(() => dispDim.GetDimension2(0) as IDimension, null);
                if (dim != null)
                {
                    var dInfo = ExtractDimensionInfo(dim);
                    item.name = dInfo.fullName;
                    item.dimensions.Add(dInfo);
                }
                else
                {
                    item.name = $"Dimension #{index}";
                }
                return item;
            }

            // 7. Generic fallback
            item.kind = "Entity";
            item.name = $"{selType} #{index}";
            return item;
        }

        private static void PopulateFeatureItem(SelectedEntityItem item, IFeature feature, bool lightweight)
        {
            string typeName = SafeCall(() => feature.GetTypeName2(), "Feature");
            bool isSketch = string.Equals(typeName, "ProfileFeature", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(typeName, "3DProfileFeature", StringComparison.OrdinalIgnoreCase);

            item.kind = isSketch ? "Sketch" : "Feature";
            item.name = SafeCall(() => feature.Name, "UnnamedFeature");
            item.featureTypeName = typeName;
            if (lightweight) { item.geometry["detailsOmitted"] = true; return; }

            // Suppression check in active configuration
            try
            {
                object suppArr = feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null);
                if (suppArr is bool[] bArr && bArr.Length > 0)
                {
                    item.suppressed = bArr[0];
                }
            }
            catch { }

            // Parent features
            try
            {
                if (feature.GetParents() is object[] parents)
                {
                    foreach (object p in parents)
                    {
                        if (p is IFeature pf && !string.IsNullOrEmpty(pf.Name))
                        {
                            item.parentFeatures.Add($"{pf.Name} ({SafeCall(() => pf.GetTypeName2(), "")})");
                        }
                    }
                }
            }
            catch { }

            // Direct child features
            try
            {
                if (feature.GetChildren() is object[] children)
                {
                    int maxChildren = Math.Min(children.Length, 12);
                    for (int c = 0; c < maxChildren; c++)
                    {
                        if (children[c] is IFeature cf && !string.IsNullOrEmpty(cf.Name))
                        {
                            item.childFeatures.Add($"{cf.Name} ({SafeCall(() => cf.GetTypeName2(), "")})");
                        }
                    }
                }
            }
            catch { }

            // Collect dimensions directly on this feature + absorbed sub-features (e.g. Sketch under Extrusion)
            var seenDimNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectFeatureDimensions(feature, item.dimensions, seenDimNames);

            try
            {
                var subFeat = feature.GetFirstSubFeature() as IFeature;
                int guard = 0;
                while (subFeat != null && guard++ < 8)
                {
                    CollectFeatureDimensions(subFeat, item.dimensions, seenDimNames);
                    subFeat = subFeat.GetNextSubFeature() as IFeature;
                }
            }
            catch { }

            // Feature 3D bounding box (critical for imported STEP features like 嘉立创 components that have no parametric sketches!)
            try
            {
                object bboxObj = null;
                if (feature.GetBox(ref bboxObj) && bboxObj is double[] fbox)
                {
                    var boxSummary = BuildBoundingBoxSummaryMm(fbox);
                    if (boxSummary != null)
                    {
                        item.geometry["boundingBox"] = boxSummary;
                    }
                }
            }
            catch { }

            // Scan cylindrical faces on features with few/no parametric dimensions (e.g. imported holes/pins/pads)
            try
            {
                if (feature.GetFaces() is object[] faces && faces.Length > 0)
                {
                    item.geometry["faceCount"] = faces.Length;
                    if (faces.Length <= 60)
                    {
                        var cylDiameters = new List<double>();
                        foreach (object fo in faces)
                        {
                            if (fo is IFace2 f && f.GetSurface() is ISurface s && s.IsCylinder() &&
                                s.CylinderParams is double[] cp && cp.Length >= 7)
                            {
                                double dMm = Math.Round(cp[6] * 2000.0, 4);
                                if (dMm > 0 && !cylDiameters.Contains(dMm))
                                {
                                    cylDiameters.Add(dMm);
                                    if (cylDiameters.Count >= 12) break;
                                }
                            }
                        }
                        if (cylDiameters.Count > 0)
                        {
                            cylDiameters.Sort();
                            item.geometry["cylinderDiametersMm"] = cylDiameters;
                        }
                    }
                }
            }
            catch { }
        }

        private static void CollectFeatureDimensions(
            IFeature feat,
            List<DimensionParamInfo> target,
            HashSet<string> seenNames)
        {
            try
            {
                var dispDim = feat.GetFirstDisplayDimension() as IDisplayDimension;
                int guard = 0;
                while (dispDim != null && guard++ < 40)
                {
                    var dim = SafeCall(() => dispDim.GetDimension2(0) as IDimension, null);
                    if (dim != null)
                    {
                        var info = ExtractDimensionInfo(dim);
                        if (!string.IsNullOrEmpty(info.fullName) && seenNames.Add(info.fullName))
                        {
                            target.Add(info);
                        }
                    }
                    dispDim = feat.GetNextDisplayDimension(dispDim) as IDisplayDimension;
                }
            }
            catch { }
        }

        private static DimensionParamInfo ExtractDimensionInfo(IDimension dim)
        {
            string fullName = SafeCall(() => dim.FullName, "");
            double sysVal = SafeCall(() => dim.SystemValue, 0.0);
            bool ro = SafeCall(() => dim.ReadOnly, false);
            int dimTypeInt = SafeCall(() => dim.GetType(), 0);
            swDimensionType_e dimType = (swDimensionType_e)dimTypeInt;

            double convertedVal;
            string unit;
            if (dimType == swDimensionType_e.swAngularDimension || dimType == swDimensionType_e.swAngularOrdinateDimension)
            {
                convertedVal = sysVal * (180.0 / Math.PI);
                unit = "deg";
            }
            else if (dimType == swDimensionType_e.swScalarDimension)
            {
                convertedVal = sysVal;
                unit = "";
            }
            else
            {
                convertedVal = sysVal * 1000.0; // meters -> mm
                unit = "mm";
            }

            return new DimensionParamInfo
            {
                fullName = fullName,
                value = convertedVal,
                unit = unit,
                rawSystemValue = sysVal,
                readOnly = ro
            };
        }

        private static void PopulateFaceItem(SelectedEntityItem item, IFace2 face, int index, bool lightweight)
        {
            item.kind = "Face";
            var ownerFeat = SafeCall(() => face.GetFeature() as IFeature, null);
            item.ownerFeatureName = SafeCall(() => ownerFeat?.Name, null);
            item.featureTypeName = SafeCall(() => ownerFeat?.GetTypeName2(), null);
            item.name = !string.IsNullOrEmpty(item.ownerFeatureName)
                ? $"面 #{index} (属于 {item.ownerFeatureName})"
                : $"面 #{index}";

            if (lightweight) { item.geometry["detailsOmitted"] = true; return; }
            double areaM2 = SafeCall(() => face.GetArea(), 0.0);
            if (areaM2 > 0)
            {
                item.geometry["areaMm2"] = Math.Round(areaM2 * 1e6, 3);
            }

            try
            {
                if (face.Normal is double[] n && n.Length >= 3)
                {
                    item.geometry["normal"] = new[]
                    {
                        Math.Round(n[0], 5),
                        Math.Round(n[1], 5),
                        Math.Round(n[2], 5)
                    };
                }
            }
            catch { }

            try
            {
                var surf = face.GetSurface() as ISurface;
                if (surf != null)
                {
                    item.geometry["surfaceType"] = FormatSurfaceIdentity(surf.Identity());
                    if (surf.IsCylinder() && surf.CylinderParams is double[] cp && cp.Length >= 7)
                    {
                        item.geometry["radiusMm"] = Math.Round(cp[6] * 1000.0, 4);
                        item.geometry["diameterMm"] = Math.Round(cp[6] * 2000.0, 4);
                        item.geometry["axis"] = new[] { Math.Round(cp[3], 4), Math.Round(cp[4], 4), Math.Round(cp[5], 4) };
                    }
                    else if (surf.IsSphere() && surf.SphereParams is double[] sp && sp.Length >= 4)
                    {
                        item.geometry["radiusMm"] = Math.Round(sp[3] * 1000.0, 4);
                        item.geometry["diameterMm"] = Math.Round(sp[3] * 2000.0, 4);
                    }
                    else if (surf.IsCone() && surf.ConeParams is double[] knp && knp.Length >= 8)
                    {
                        item.geometry["radiusMm"] = Math.Round(knp[6] * 1000.0, 4);
                        item.geometry["diameterMm"] = Math.Round(knp[6] * 2000.0, 4);
                        item.geometry["halfAngleDeg"] = Math.Round(knp[7] * (180.0 / Math.PI), 4);
                    }
                }
            }
            catch { }

            try
            {
                if (face.GetBox() is double[] box && box.Length >= 6)
                {
                    var boxSummary = BuildBoundingBoxSummaryMm(box);
                    if (boxSummary != null)
                    {
                        item.geometry["boundingBox"] = boxSummary;
                    }
                }
            }
            catch { }

            // Extract boundary edge lengths & circular hole diameters directly on this face (up to 24 boundary edges)
            try
            {
                if (face.GetEdges() is object[] edges && edges.Length > 0 && edges.Length <= 24)
                {
                    var lineLengths = new List<double>();
                    var circleDiams = new List<double>();
                    foreach (object eo in edges)
                    {
                        if (eo is IEdge fe)
                        {
                            var c = fe.GetCurve() as ICurve;
                            var cp = fe.GetCurveParams3() as ICurveParamData;
                            if (c != null && c.IsCircle() && c.CircleParams is double[] cir && cir.Length >= 7)
                            {
                                double dMm = Math.Round(cir[6] * 2000.0, 4);
                                if (dMm > 0 && !circleDiams.Contains(dMm)) circleDiams.Add(dMm);
                            }
                            else if (c != null && cp != null)
                            {
                                double lenMm = Math.Round(c.GetLength3(cp.UMinValue, cp.UMaxValue) * 1000.0, 4);
                                if (lenMm > 0 && !lineLengths.Contains(lenMm)) lineLengths.Add(lenMm);
                            }
                        }
                    }
                    if (lineLengths.Count > 0) item.geometry["boundaryEdgeLengthsMm"] = lineLengths;
                    if (circleDiams.Count > 0) item.geometry["boundaryCircleDiametersMm"] = circleDiams;
                }
            }
            catch { }

            // Also attach owning feature's parametric & sketch dimensions when clicking a 3D face in the viewport!
            if (ownerFeat != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectFeatureDimensions(ownerFeat, item.dimensions, seen);
                try
                {
                    var sub = ownerFeat.GetFirstSubFeature() as IFeature;
                    int guard = 0;
                    while (sub != null && guard++ < 6)
                    {
                        CollectFeatureDimensions(sub, item.dimensions, seen);
                        sub = sub.GetNextSubFeature() as IFeature;
                    }
                }
                catch { }
            }
        }

        private static void PopulateEdgeItem(SelectedEntityItem item, IEdge edge, int index, bool lightweight)
        {
            item.kind = "Edge";
            item.name = $"边线 #{index}";
            if (lightweight) { item.geometry["detailsOmitted"] = true; return; }

            try
            {
                if (edge.GetTwoAdjacentFaces2() is object[] faces && faces.Length > 0 && faces[0] is IFace2 adjFace)
                {
                    var feat = adjFace.GetFeature() as IFeature;
                    if (feat != null)
                    {
                        item.ownerFeatureName = feat.Name;
                        item.name = $"边线 #{index} (邻接 {feat.Name})";
                    }
                }
            }
            catch { }

            try
            {
                var curve = edge.GetCurve() as ICurve;
                var curveParams = edge.GetCurveParams3() as ICurveParamData;
                if (curve != null)
                {
                    item.geometry["curveType"] = FormatCurveIdentity(curve.Identity());
                    if (curve.IsCircle() && curve.CircleParams is double[] cir && cir.Length >= 7)
                    {
                        item.geometry["radiusMm"] = Math.Round(cir[6] * 1000.0, 4);
                        item.geometry["diameterMm"] = Math.Round(cir[6] * 2000.0, 4);
                        item.geometry["centerMm"] = new[]
                        {
                            Math.Round(cir[0] * 1000.0, 3),
                            Math.Round(cir[1] * 1000.0, 3),
                            Math.Round(cir[2] * 1000.0, 3)
                        };
                    }
                }
                if (curve != null && curveParams != null)
                {
                    double uMin = curveParams.UMinValue;
                    double uMax = curveParams.UMaxValue;
                    double lenM = curve.GetLength3(uMin, uMax);
                    if (lenM > 0)
                    {
                        item.geometry["lengthMm"] = Math.Round(lenM * 1000.0, 3);
                    }
                    if (curveParams.StartPoint is double[] sp && sp.Length >= 3)
                    {
                        item.geometry["startPointMm"] = new[]
                        {
                            Math.Round(sp[0] * 1000.0, 3),
                            Math.Round(sp[1] * 1000.0, 3),
                            Math.Round(sp[2] * 1000.0, 3)
                        };
                    }
                    if (curveParams.EndPoint is double[] ep && ep.Length >= 3)
                    {
                        item.geometry["endPointMm"] = new[]
                        {
                            Math.Round(ep[0] * 1000.0, 3),
                            Math.Round(ep[1] * 1000.0, 3),
                            Math.Round(ep[2] * 1000.0, 3)
                        };
                    }
                }
            }
            catch { }
        }

        private static void PopulateVertexItem(SelectedEntityItem item, IVertex vertex, int index)
        {
            item.kind = "Vertex";
            item.name = $"顶点 #{index}";
            try
            {
                if (vertex.GetPoint() is double[] pt && pt.Length >= 3)
                {
                    item.geometry["pointMm"] = new[]
                    {
                        Math.Round(pt[0] * 1000.0, 3),
                        Math.Round(pt[1] * 1000.0, 3),
                        Math.Round(pt[2] * 1000.0, 3)
                    };
                }
            }
            catch { }
        }

        private static void PopulateComponentItem(SelectedEntityItem item, IComponent2 comp, bool lightweight)
        {
            item.kind = "Component";
            item.name = item.componentName ?? SafeCall(() => comp.Name2, "Component");
            item.componentName = item.name;
            item.referencedPath = SafeCall(() => comp.GetPathName(), "");
            item.suppressed = SafeCall(() => comp.IsSuppressed(), false);

            string refCfg = SafeCall(() => comp.ReferencedConfiguration, "");
            if (!string.IsNullOrEmpty(refCfg))
            {
                item.geometry["referencedConfiguration"] = refCfg;
            }

            if (lightweight)
            {
                item.geometry["detailsOmitted"] = true;
                return;
            }
            try
            {
                var xform = comp.Transform2;
                if (xform?.ArrayData is double[] m && m.Length >= 12)
                {
                    item.geometry["originMm"] = new[]
                    {
                        Math.Round(m[9] * 1000.0, 3),
                        Math.Round(m[10] * 1000.0, 3),
                        Math.Round(m[11] * 1000.0, 3)
                    };
                }
            }
            catch { }

            // Assembly component 3D bounding box (gives exact overall L x W x H in mm even for imported STEP components!)
            try
            {
                if (comp.GetBox(false, false) is double[] cbox && cbox.Length >= 6)
                {
                    var boxSummary = BuildBoundingBoxSummaryMm(cbox);
                    if (boxSummary != null)
                    {
                        item.geometry["boundingBox"] = boxSummary;
                    }
                }
            }
            catch { }

            // Also extract key driving dimensions from the component's underlying part model (up to 25 dimensions)
            try
            {
                if (comp.GetModelDoc2() is IModelDoc2 compDoc)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var feat = compDoc.FirstFeature() as IFeature;
                    int featGuard = 0;
                    while (feat != null && featGuard++ < 35 && item.dimensions.Count < 25)
                    {
                        CollectFeatureDimensions(feat, item.dimensions, seen);
                        feat = feat.GetNextFeature() as IFeature;
                    }
                }
            }
            catch { }
        }

        private static string TryGetPersistReferenceBase64(IModelDoc2 doc, object obj)
        {
            try
            {
                if (doc?.Extension == null || obj == null) return null;
                if (doc.Extension.GetPersistReference3(obj) is byte[] bytes && bytes.Length > 0)
                {
                    return Convert.ToBase64String(bytes);
                }
            }
            catch { }
            return null;
        }

        private static string FormatDocumentType(int docType)
        {
            switch ((swDocumentTypes_e)docType)
            {
                case swDocumentTypes_e.swDocPART: return "Part";
                case swDocumentTypes_e.swDocASSEMBLY: return "Assembly";
                case swDocumentTypes_e.swDocDRAWING: return "Drawing";
                default: return "None";
            }
        }

        private static string FormatSurfaceIdentity(int id)
        {
            switch (id)
            {
                case 4001: return "Plane";
                case 4002: return "Cylinder";
                case 4003: return "Cone";
                case 4004: return "Sphere";
                case 4005: return "Torus";
                case 4006: return "BSpline";
                case 4007: return "Blend";
                case 4008: return "Offset";
                case 4009: return "Extrusion";
                case 4010: return "Revolution";
                default: return $"Surface({id})";
            }
        }

        private static string FormatCurveIdentity(int id)
        {
            switch (id)
            {
                case 3001: return "Line";
                case 3002: return "Circle";
                case 3003: return "Ellipse";
                case 3004: return "Intersection";
                case 3005: return "BSpline";
                case 3006: return "SpCurve";
                case 3008: return "ConstParam";
                case 3009: return "Trimmed";
                default: return $"Curve({id})";
            }
        }

        private static T SafeCall<T>(Func<T> fn, T fallback)
        {
            try { return fn(); }
            catch { return fallback; }
        }

        public void Dispose()
        {
            DetachLiveEvents();
        }
    }
}
