using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// High-efficiency closed-loop geometric verification & compact 2x2 preview compositor.
    /// Replaces repetitive multi-view screenshot loops with exact Parasolid-kernel JSON assertions
    /// (~150-400 tokens, 0.001 mm precision) and a single labeled 2x2 composite image fallback.
    /// </summary>
    public static class VerificationModule
    {
        private const double MM_EPS = 0.001;
        private static readonly ConcurrentDictionary<string, Dictionary<string, object>> Snapshots =
            new ConcurrentDictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);

        private static string SnapshotDirectory =>
            Path.Combine(Path.GetTempPath(), "SolidWorksAcpSnapshots");

        #region 1. verify (Fast Part/Assembly Health & Pose Check)

        public static Dictionary<string, object> Verify(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc == null) throw new InvalidOperationException("当前没有打开的活动文档。");

            var filters = ParseStringList(args, "components");
            bool selectedOnly = JsonHelper.GetBool(args, "selected", false);
            int maxErrors = Math.Max(1, Math.Min(100, JsonHelper.GetInt(args, "max-errors", JsonHelper.GetInt(args, "maxErrors", 25))));
            int maxPoses = Math.Max(1, Math.Min(100, JsonHelper.GetInt(args, "max-poses", JsonHelper.GetInt(args, "maxPoses", 40))));

            bool hasIncludePoses = args != null && (args.ContainsKey("include-poses") || args.ContainsKey("includePoses"));
            bool includePoses = hasIncludePoses
                ? JsonHelper.GetBool(args, "include-poses", JsonHelper.GetBool(args, "includePoses", true))
                : true;

            int docType = doc.GetType();
            string docTypeName = SwModuleHelpers.DocTypeName(docType);
            string docName = SwModuleHelpers.Safe(() => doc.GetTitle(), "");
            string configName = SwModuleHelpers.Safe(() => doc.ConfigurationManager?.ActiveConfiguration?.Name, "");
            bool dirty = SwModuleHelpers.Safe(() => doc.GetSaveFlag(), false);

            var featureErrors = new List<Dictionary<string, object>>();
            int rebuildErrorCount = 0;
            int rebuildWarningCount = 0;
            int totalFeatures = 0;

            var mateIssues = new List<Dictionary<string, object>>();
            int mateTotal = 0, mateOk = 0, mateErrorCount = 0, mateWarningCount = 0, mateSuppressed = 0;

            var feat = doc.FirstFeature() as IFeature;
            int featGuard = 0;
            while (feat != null && featGuard++ < 5000)
            {
                string fType = SwModuleHelpers.Safe(() => feat.GetTypeName2(), "");
                if (!IsNoisySystemFolder(fType))
                {
                    totalFeatures++;
                    bool isWarn = false;
                    int errCode = SwModuleHelpers.Safe(() => feat.GetErrorCode2(out isWarn), 0);
                    if (errCode != 0)
                    {
                        if (isWarn) rebuildWarningCount++;
                        else rebuildErrorCount++;

                        if (featureErrors.Count < maxErrors)
                        {
                            featureErrors.Add(new Dictionary<string, object>
                            {
                                ["name"] = SwModuleHelpers.Safe(() => feat.Name, ""),
                                ["type"] = fType,
                                ["errorCode"] = errCode,
                                ["warning"] = isWarn
                            });
                        }
                    }
                }

                if (string.Equals(fType, "MateGroup", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = SwModuleHelpers.Safe(() => feat.GetFirstSubFeature() as IFeature, null);
                    int mGuard = 0;
                    while (sub != null && mGuard++ < 5000)
                    {
                        mateTotal++;
                        bool mSup = IsFeatureSuppressed(sub);
                        bool mWarn = false;
                        int mErr = SwModuleHelpers.Safe(() => sub.GetErrorCode2(out mWarn), 0);

                        if (mSup) mateSuppressed++;
                        if (mErr != 0)
                        {
                            if (mWarn) mateWarningCount++;
                            else mateErrorCount++;
                        }
                        else if (!mSup)
                        {
                            mateOk++;
                        }

                        if (mErr != 0 || mSup)
                        {
                            if (mateIssues.Count < maxErrors)
                            {
                                mateIssues.Add(new Dictionary<string, object>
                                {
                                    ["name"] = SwModuleHelpers.Safe(() => sub.Name, ""),
                                    ["type"] = SwModuleHelpers.Safe(() => sub.GetTypeName2(), ""),
                                    ["errorCode"] = mErr,
                                    ["suppressed"] = mSup
                                });
                            }
                        }

                        sub = SwModuleHelpers.Safe(() => sub.GetNextSubFeature() as IFeature, null);
                    }
                }

                feat = SwModuleHelpers.Safe(() => feat.GetNextFeature() as IFeature, null);
            }

            var result = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "verify",
                ["document"] = new Dictionary<string, object>
                {
                    ["name"] = docName,
                    ["type"] = docTypeName,
                    ["config"] = configName,
                    ["dirty"] = dirty,
                    ["rebuildErrorCount"] = rebuildErrorCount,
                    ["rebuildWarningCount"] = rebuildWarningCount
                },
                ["featureErrors"] = featureErrors
            };
            int totalIssues = rebuildErrorCount + rebuildWarningCount;
            if (totalIssues > featureErrors.Count)
            {
                result["featureErrorsTruncated"] = totalIssues - featureErrors.Count;
            }

            if (docType == (int)swDocumentTypes_e.swDocASSEMBLY && doc is IAssemblyDoc assy)
            {
                var matesSummary = new Dictionary<string, object>
                {
                    ["total"] = mateTotal,
                    ["ok"] = mateOk,
                    ["errorCount"] = mateErrorCount,
                    ["warningCount"] = mateWarningCount,
                    ["suppressed"] = mateSuppressed,
                    ["issues"] = mateIssues
                };
                int mateIssueTotal = mateErrorCount + mateWarningCount + mateSuppressed;
                if (mateIssueTotal > mateIssues.Count)
                {
                    matesSummary["truncated"] = mateIssueTotal - mateIssues.Count;
                }
                result["mates"] = matesSummary;

                var selectedNames = selectedOnly ? GetSelectedComponentNames(doc) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool hasFilter = filters.Count > 0 || selectedOnly;

                int compTotal = 0, compFixed = 0, compFloating = 0, compSuppressed = 0, compUnderDefined = 0;
                var poses = new List<Dictionary<string, object>>();
                int poseMatches = 0;

                object[] allComps = SwModuleHelpers.Safe(() => assy.GetComponents(false) as object[], null);
                if (allComps != null)
                {
                    foreach (object co in allComps)
                    {
                        if (!(co is IComponent2 c)) continue;
                        compTotal++;
                        bool isSup = SwModuleHelpers.Safe(() => c.IsSuppressed(), false);
                        bool isFix = SwModuleHelpers.Safe(() => c.IsFixed(), false);
                        if (isSup) compSuppressed++;
                        if (isFix) compFixed++;
                        else if (!isSup) compFloating++;

                        if (!isSup && !isFix)
                        {
                            int cs = SwModuleHelpers.Safe(() => c.GetConstrainedStatus(), -1);
                            if (cs == (int)swConstrainedStatus_e.swUnderConstrained)
                            {
                                compUnderDefined++;
                            }
                        }
                    }
                }

                // Auto-compact poses when assembly is huge and no explicit filter/flag was passed
                bool emitPoses = includePoses && (hasFilter || hasIncludePoses || compTotal <= 80);
                if (emitPoses)
                {
                    object[] poseSource = hasFilter
                        ? allComps
                        : SwModuleHelpers.Safe(() => assy.GetComponents(true) as object[], null);

                    if (poseSource != null)
                    {
                        foreach (object co in poseSource)
                        {
                            if (!(co is IComponent2 c)) continue;
                            string name = SwModuleHelpers.Safe(() => c.Name2, "");
                            if (selectedOnly && !selectedNames.Contains(name)) continue;
                            if (filters.Count > 0 && !MatchesAnyFilter(name, filters)) continue;
                            if (hasFilter && poses.Count >= maxPoses) { poseMatches++; continue; }
                            bool isSup = SwModuleHelpers.Safe(() => c.IsSuppressed(), false);
                            if (!hasFilter && isSup) continue;

                            poseMatches++;
                            if (poses.Count < maxPoses)
                            {
                                poses.Add(BuildComponentPose(c, name, isSup, SwModuleHelpers.Safe(() => c.IsFixed(), false)));
                            }
                        }
                    }
                }

                result["components"] = new Dictionary<string, object>
                {
                    ["total"] = compTotal,
                    ["fixed"] = compFixed,
                    ["floating"] = compFloating,
                    ["suppressed"] = compSuppressed,
                    ["underDefinedEstimate"] = compUnderDefined
                };

                if (emitPoses)
                {
                    result["poses"] = poses;
                    if (poseMatches > poses.Count)
                    {
                        result["posesTruncated"] = poseMatches - poses.Count;
                    }
                }
            }
            else if (docType == (int)swDocumentTypes_e.swDocPART && doc is IPartDoc part)
            {
                var mp = JsonHelper.GetBool(args, "include-mass", JsonHelper.GetBool(args, "includeMass", true))
                    ? SwModuleHelpers.Safe(() => doc.Extension?.CreateMassProperty() as IMassProperty, null) : null;
                if (mp != null)
                {
                    var com = SwModuleHelpers.Safe(() => mp.CenterOfMass as double[], null);
                    var massDict = new Dictionary<string, object>
                    {
                        ["massG"] = R3(mp.Mass * 1000.0),
                        ["volumeMm3"] = R3(mp.Volume * 1e9),
                        ["areaMm2"] = R3(mp.SurfaceArea * 1e6)
                    };
                    if (com != null && com.Length >= 3)
                    {
                        massDict["comMm"] = Vec3Mm(com[0], com[1], com[2]);
                    }
                    result["massProps"] = massDict;
                }

                var box = SwModuleHelpers.Safe(() => part.GetPartBox(true) as double[], null);
                if (box != null && box.Length >= 6)
                {
                    AddBboxFields(result, box);
                }

                var solidBodies = SwModuleHelpers.Safe(() => part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[], null);
                var surfBodies = SwModuleHelpers.Safe(() => part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[], null);
                result["solidBodyCount"] = solidBodies != null ? solidBodies.Length : 0;
                result["surfaceBodyCount"] = surfBodies != null ? surfBodies.Length : 0;
            }

            return result;
        }

        #endregion

        #region 2. interference (Native SolidWorks Interference Detection)

        public static Dictionary<string, object> Interference(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY || !(doc is IAssemblyDoc assy))
            {
                throw new InvalidOperationException("interference 仅适用于装配体文档（.SLDASM）。");
            }

            var filters = ParseStringList(args, "components");
            bool coincide = JsonHelper.GetBool(args, "coincidence-as-interference",
                JsonHelper.GetBool(args, "treatCoincidenceAsInterference", false));
            int maxPairs = Math.Max(1, Math.Min(100, JsonHelper.GetInt(args, "max-pairs",
                JsonHelper.GetInt(args, "maxPairs", 20))));

            var mgr = assy.InterferenceDetectionManager;
            if (mgr == null)
            {
                throw new InvalidOperationException("无法初始化装配体干涉检查管理器。");
            }

            try
            {
                mgr.TreatCoincidenceAsInterference = coincide;
                mgr.TreatSubAssembliesAsComponents = JsonHelper.GetBool(args, "treatSubAssembliesAsComponents", false);
                mgr.IncludeMultibodyPartInterferences = true;
                mgr.IgnoreHiddenBodies = true;

                object rawList = mgr.GetInterferences();
                int matchedCount = 0;
                double totalVolMm3 = 0.0;
                var pairs = new List<Dictionary<string, object>>();

                if (rawList is object[] arr)
                {
                    foreach (object item in arr)
                    {
                        if (!(item is IInterference inf)) continue;

                        string nameA = "", nameB = "";
                        if (inf.Components is object[] icomps)
                        {
                            if (icomps.Length > 0 && icomps[0] is IComponent2 ca) nameA = SwModuleHelpers.Safe(() => ca.Name2, "");
                            if (icomps.Length > 1 && icomps[1] is IComponent2 cb) nameB = SwModuleHelpers.Safe(() => cb.Name2, "");
                        }

                        if (filters.Count > 0 && !MatchesAnyFilter(nameA, filters) && !MatchesAnyFilter(nameB, filters))
                        {
                            continue;
                        }

                        matchedCount++;
                        double volMm3 = R3(inf.Volume * 1e9);
                        totalVolMm3 += volMm3;

                        if (pairs.Count < maxPairs)
                        {
                            var pair = new Dictionary<string, object>
                            {
                                ["a"] = nameA,
                                ["b"] = nameB,
                                ["volumeMm3"] = volMm3
                            };

                            var infBody = SwModuleHelpers.Safe(() => inf.GetInterferenceBody() as IBody2, null);
                            if (infBody != null)
                            {
                                var b = SwModuleHelpers.Safe(() => infBody.GetBodyBox() as double[], null);
                                if (b != null && b.Length >= 6)
                                {
                                    pair["centroidMm"] = Vec3Mm((b[0] + b[3]) * 0.5, (b[1] + b[4]) * 0.5, (b[2] + b[5]) * 0.5);
                                }
                            }

                            pairs.Add(pair);
                        }
                    }
                }

                var result = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["action"] = "interference",
                    ["clean"] = matchedCount == 0,
                    ["interferenceCount"] = matchedCount,
                    ["totalVolumeMm3"] = R3(totalVolMm3),
                    ["pairs"] = pairs
                };
                if (matchedCount > pairs.Count)
                {
                    result["truncated"] = matchedCount - pairs.Count;
                }
                return result;
            }
            finally
            {
                try { mgr.Done(); } catch { }
            }
        }

        #endregion

        #region 3. clearance (Component Clearance & Sensor Scan-Plane Occlusion)

        public static Dictionary<string, object> Clearance(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY || !(doc is IAssemblyDoc assy))
            {
                throw new InvalidOperationException("clearance 仅适用于装配体文档（.SLDASM）。");
            }

            string scanOriginStr = JsonHelper.GetString(args, "scan-origin", JsonHelper.GetString(args, "scanOrigin", null));
            if (!string.IsNullOrWhiteSpace(scanOriginStr) || (args != null && args.ContainsKey("plane")))
            {
                return ClearanceScanPlane(doc, assy, args);
            }

            string fromFilter = JsonHelper.GetString(args, "from", null);
            if (string.IsNullOrWhiteSpace(fromFilter))
            {
                throw new InvalidOperationException("请提供 --from <compA>（组件间隙模式）或 --scan-origin <x,y,z> --plane <xz|xy|yz>（传感器扫描平面遮挡模式）。");
            }
            string toFilter = JsonHelper.GetString(args, "to", null);

            var allComps = SwModuleHelpers.Safe(() => assy.GetComponents(false) as object[], null) ?? new object[0];
            var compA = FindComponent(allComps, fromFilter);
            if (compA == null)
            {
                throw new InvalidOperationException($"未找到源组件 `{fromFilter}`。");
            }

            double[] boxA = GetComponentWorldBoxMm(compA);
            if (boxA == null)
            {
                throw new InvalidOperationException($"无法读取组件 `{compA.Name2}` 的包围盒。");
            }

            if (!string.IsNullOrWhiteSpace(toFilter))
            {
                var compB = FindComponent(allComps, toFilter);
                if (compB == null)
                {
                    throw new InvalidOperationException($"未找到目标组件 `{toFilter}`。");
                }
                var pair = MeasureComponentClearance(doc, compA, boxA, compB, exact: true);
                pair["ok"] = true;
                pair["action"] = "clearance";
                pair["mode"] = "pair";
                return pair;
            }

            // Compare compA against all other non-suppressed leaf/solid components using AABB pre-filter + exact Parasolid on closest 12
            var candidates = new List<(IComponent2 comp, double[] box, AabbClearance aabb)>();
            string sourceName = compA.Name2;
            foreach (object co in allComps)
            {
                if (!(co is IComponent2 cb)) continue;
                if (SwModuleHelpers.Safe(() => cb.IsSuppressed(), false)) continue;
                string nameB = SwModuleHelpers.Safe(() => cb.Name2, "");
                if (string.Equals(nameB, sourceName, StringComparison.OrdinalIgnoreCase)) continue;
                if (nameB.StartsWith(sourceName + "/", StringComparison.OrdinalIgnoreCase)) continue;
                if (sourceName.StartsWith(nameB + "/", StringComparison.OrdinalIgnoreCase)) continue;

                var boxB = GetComponentWorldBoxMm(cb);
                if (boxB == null) continue;
                var aabb = ComputeAabbClearance(boxA, boxB);
                candidates.Add((cb, boxB, aabb));
            }

            candidates.Sort((x, y) => x.aabb.GapMm.CompareTo(y.aabb.GapMm));
            int cap = 15;
            var results = new List<Dictionary<string, object>>();
            for (int i = 0; i < Math.Min(cap, candidates.Count); i++)
            {
                var c = candidates[i];
                bool doExact = i < 12;
                var entry = MeasureComponentClearance(doc, compA, boxA, c.comp, doExact, c.box);
                entry.Remove("from");
                results.Add(entry);
            }

            results.Sort((x, y) =>
            {
                double dx = Convert.ToDouble(x["minDistanceMm"], CultureInfo.InvariantCulture);
                double dy = Convert.ToDouble(y["minDistanceMm"], CultureInfo.InvariantCulture);
                return dx.CompareTo(dy);
            });

            var resp = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "clearance",
                ["mode"] = "nearest",
                ["from"] = compA.Name2,
                ["nearest"] = results
            };
            if (candidates.Count > cap) resp["truncated"] = candidates.Count - cap;
            return resp;
        }

        private static Dictionary<string, object> MeasureComponentClearance(IModelDoc2 doc, IComponent2 compA, double[] boxA, IComponent2 compB, bool exact, double[] cachedBox = null)
        {
            double[] boxB = cachedBox ?? GetComponentWorldBoxMm(compB);
            var aabb = boxB != null ? ComputeAabbClearance(boxA, boxB) : new AabbClearance();

            double minDistMm = aabb.GapMm;
            string source = "aabb";
            double[] ptAMm = null, ptBMm = null;

            if (exact)
            {
                try
                {
                    object pt1Obj = null, pt2Obj = null;
                    double dM = doc.ClosestDistance(compA, compB, out pt1Obj, out pt2Obj);
                    if (dM >= 0 && !double.IsNaN(dM) && !double.IsInfinity(dM))
                    {
                        minDistMm = R3(dM * 1000.0);
                        source = "parasolid";
                        if (pt1Obj is double[] p1 && p1.Length >= 3) ptAMm = Vec3Mm(p1[0], p1[1], p1[2]);
                        if (pt2Obj is double[] p2 && p2.Length >= 3) ptBMm = Vec3Mm(p2[0], p2[1], p2[2]);
                    }
                }
                catch
                {
                    // Fallback to AABB estimate
                }
            }

            string status;
            if (aabb.DxMm < -MM_EPS && aabb.DyMm < -MM_EPS && aabb.DzMm < -MM_EPS && minDistMm <= MM_EPS)
            {
                status = "overlapping";
            }
            else if (minDistMm <= 0.01)
            {
                status = "touching";
            }
            else
            {
                status = "clear";
            }

            var dict = new Dictionary<string, object>
            {
                ["from"] = SwModuleHelpers.Safe(() => compA.Name2, ""),
                ["to"] = SwModuleHelpers.Safe(() => compB.Name2, ""),
                ["minDistanceMm"] = R3(minDistMm),
                ["status"] = status,
                ["dxMm"] = R3(aabb.DxMm),
                ["dyMm"] = R3(aabb.DyMm),
                ["dzMm"] = R3(aabb.DzMm),
                ["source"] = source
            };
            if (ptAMm != null) dict["pointAMm"] = ptAMm;
            if (ptBMm != null) dict["pointBMm"] = ptBMm;
            return dict;
        }

        private static Dictionary<string, object> ClearanceScanPlane(IModelDoc2 doc, IAssemblyDoc assy, Dictionary<string, object> args)
        {
            double[] originMm = ParseVec3(JsonHelper.GetString(args, "scan-origin", JsonHelper.GetString(args, "scanOrigin", "0,0,0")));
            string plane = (JsonHelper.GetString(args, "plane", "xz") ?? "xz").Trim().ToLowerInvariant();
            if (plane != "xz" && plane != "xy" && plane != "yz") plane = "xz";

            double radiusMm = SwModuleHelpers.GetDouble(args, "radius", 1000.0);
            if (radiusMm <= 0) radiusMm = 1000.0;
            double bandMm = Math.Max(0.1, SwModuleHelpers.GetDouble(args, "band", 10.0));
            int rays = Math.Max(8, Math.Min(360, JsonHelper.GetInt(args, "rays", 36)));
            var ignoreList = ParseStringList(args, "ignore");

            int normalAxis = plane == "xz" ? 1 : (plane == "xy" ? 2 : 0);
            int uAxis = normalAxis == 0 ? 1 : 0;
            int vAxis = normalAxis == 2 ? 1 : 2;
            double planeCoordMm = originMm[normalAxis];

            var allComps = SwModuleHelpers.Safe(() => assy.GetComponents(false) as object[], null) ?? new object[0];
            var candidateBodies = new List<object>();
            var bodyOwnerNames = new List<string>();
            var marginInputs = new List<ScanMarginInput>();

            foreach (object co in allComps)
            {
                if (!(co is IComponent2 c)) continue;
                if (SwModuleHelpers.Safe(() => c.IsSuppressed(), false)) continue;
                string cName = SwModuleHelpers.Safe(() => c.Name2, "");
                if (ignoreList.Count > 0 && MatchesAnyFilter(cName, ignoreList)) continue;

                var boxMm = GetComponentWorldBoxMm(c);
                if (boxMm == null) continue;

                // Check in-plane radial relevance
                double du = AxisGap(boxMm[uAxis], boxMm[uAxis + 3], originMm[uAxis], originMm[uAxis]);
                double dv = AxisGap(boxMm[vAxis], boxMm[vAxis + 3], originMm[vAxis], originMm[vAxis]);
                double inPlaneDist = Math.Sqrt(Math.Max(0, du) * Math.Max(0, du) + Math.Max(0, dv) * Math.Max(0, dv));
                if (inPlaneDist > radiusMm) continue;

                // Only resolve document types for radially relevant components.
                var cDoc = SwModuleHelpers.Safe(() => c.GetModelDoc2() as IModelDoc2, null);
                if (cDoc != null && cDoc.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY) continue;

                marginInputs.Add(new ScanMarginInput
                {
                    Component = cName,
                    MinCoordMm = boxMm[normalAxis],
                    MaxCoordMm = boxMm[normalAxis + 3]
                });

                // Only collect solid bodies for components whose AABB intersects the scan band
                if (boxMm[normalAxis] <= planeCoordMm + bandMm && boxMm[normalAxis + 3] >= planeCoordMm - bandMm)
                {
                    if (SwModuleHelpers.Safe(() => c.GetBodies3((int)swBodyType_e.swSolidBody, out object _), null) is object[] bodies)
                    {
                        foreach (object bo in bodies)
                        {
                            if (bo is IBody2)
                            {
                                candidateBodies.Add(bo);
                                bodyOwnerNames.Add(cName);
                            }
                        }
                    }
                }
            }

            var verticalMargins = EvaluateScanPlaneMargins(marginInputs, planeCoordMm, bandMm, 15, plane == "xz");
            var occluders = new List<Dictionary<string, object>>();
            double minClearanceMm = radiusMm;

            // Exact Parasolid raycast via IModelDoc2.RayIntersections (does not alter UI selection)
            if (candidateBodies.Count > 0)
            {
                double oxM = originMm[0] / 1000.0;
                double oyM = originMm[1] / 1000.0;
                double ozM = originMm[2] / 1000.0;
                double radiusM = radiusMm / 1000.0;

                object[] bodiesArr = candidateBodies.ToArray();
                double[] basePts = new double[rays * 3];
                double[] vectors = new double[rays * 3];

                for (int r = 0; r < rays; r++)
                {
                    double azRad = (2.0 * Math.PI * r) / rays;
                    basePts[r * 3 + 0] = oxM;
                    basePts[r * 3 + 1] = oyM;
                    basePts[r * 3 + 2] = ozM;

                    double[] dir = new double[3];
                    dir[uAxis] = Math.Cos(azRad);
                    dir[vAxis] = Math.Sin(azRad);
                    dir[normalAxis] = 0.0;

                    vectors[r * 3 + 0] = dir[0];
                    vectors[r * 3 + 1] = dir[1];
                    vectors[r * 3 + 2] = dir[2];
                }

                try
                {
                    int hitCount = doc.RayIntersections(
                        bodiesArr,
                        basePts,
                        vectors,
                        (int)swRayPtsOpts_e.swRayPtsOptsENTRY_EXIT,
                        0.0005,
                        0.0);

                    if (hitCount > 0 && doc.GetRayIntersectionsPoints() is double[] pts && pts.Length >= 9)
                    {
                        var perRayClosest = new Dictionary<int, (string comp, double distMm)>();
                        int stride = 9; // [bodyIdx, rayIdx, type, x, y, z, normalX, normalY, normalZ]
                        for (int i = 0; i + stride - 1 < pts.Length; i += stride)
                        {
                            int bodyIdx = (int)Math.Round(pts[i]);
                            int rayIdx = (int)Math.Round(pts[i + 1]);
                            double hx = pts[i + 3] * 1000.0;
                            double hy = pts[i + 4] * 1000.0;
                            double hz = pts[i + 5] * 1000.0;
                            double dx = hx - originMm[0];
                            double dy = hy - originMm[1];
                            double dz = hz - originMm[2];
                            double distMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);

                            if (distMm > radiusMm || distMm < 0.01) continue;

                            string compName = (bodyIdx >= 0 && bodyIdx < bodyOwnerNames.Count) ? bodyOwnerNames[bodyIdx] : "unknown";
                            if (!perRayClosest.TryGetValue(rayIdx, out var prev) || distMm < prev.distMm)
                            {
                                perRayClosest[rayIdx] = (compName, distMm);
                            }
                        }

                        var sortedHits = perRayClosest
                            .OrderBy(kv => kv.Value.distMm)
                            .ToList();

                        if (sortedHits.Count > 0)
                        {
                            minClearanceMm = sortedHits[0].Value.distMm;
                        }

                        int occCap = 20;
                        foreach (var kv in sortedHits.Take(occCap))
                        {
                            double azDeg = R3((360.0 * kv.Key) / rays);
                            occluders.Add(new Dictionary<string, object>
                            {
                                ["component"] = kv.Value.comp,
                                ["azimuthDeg"] = azDeg,
                                ["distanceMm"] = R3(kv.Value.distMm)
                            });
                        }
                    }
                }
                catch
                {
                    // If RayIntersections fails on a complex body, fall back to AABB band report
                }
            }

            var result = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "clearance",
                ["mode"] = "scan_plane",
                ["clear"] = occluders.Count == 0,
                ["plane"] = plane,
                ["originMm"] = new[] { R3(originMm[0]), R3(originMm[1]), R3(originMm[2]) },
                ["radiusMm"] = R3(radiusMm),
                ["bandMm"] = R3(bandMm),
                ["rays"] = rays,
                ["minClearanceMm"] = R3(minClearanceMm),
                ["verticalMarginsMm"] = verticalMargins,
                ["occluders"] = occluders
            };
            return result;
        }

        #endregion

        #region 4. snapshot & diff (Incremental State Diff)

        public static Dictionary<string, object> Snapshot(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string tag = SanitizeTag(JsonHelper.GetString(args, "tag", "latest"));
            var state = CaptureState(doc);
            Snapshots[tag] = state;

            string savedPath = "";
            try
            {
                Directory.CreateDirectory(SnapshotDirectory);
                savedPath = Path.Combine(SnapshotDirectory, tag + ".json");
                File.WriteAllText(savedPath, JsonHelper.Serialize(state), new UTF8Encoding(false));
            }
            catch { }

            var docInfo = state["document"] as Dictionary<string, object>;
            var feats = state.ContainsKey("features") ? state["features"] as List<object> : null;
            var comps = state.ContainsKey("components") ? state["components"] as List<object> : null;
            var mates = state.ContainsKey("mates") ? state["mates"] as Dictionary<string, object> : null;

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "snapshot",
                ["tag"] = tag,
                ["document"] = docInfo != null ? JsonHelper.GetString(docInfo, "name", "") : "",
                ["featureCount"] = feats != null ? feats.Count : 0,
                ["errorCount"] = docInfo != null ? JsonHelper.GetInt(docInfo, "rebuildErrorCount", 0) : 0,
                ["componentCount"] = comps != null ? comps.Count : 0,
                ["mateCount"] = mates != null ? JsonHelper.GetInt(mates, "total", 0) : 0,
                ["savedPath"] = savedPath
            };
        }

        public static Dictionary<string, object> Diff(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string tag = SanitizeTag(JsonHelper.GetString(args, "since", JsonHelper.GetString(args, "tag", "latest")));
            if (!Snapshots.TryGetValue(tag, out var before))
            {
                string filePath = Path.Combine(SnapshotDirectory, tag + ".json");
                if (File.Exists(filePath))
                {
                    before = JsonHelper.DeserializeObject(File.ReadAllText(filePath, Encoding.UTF8));
                    if (before != null) Snapshots[tag] = before;
                }
            }

            if (before == null)
            {
                throw new InvalidOperationException($"未找到快照 `{tag}`。请先运行 `sw-cli snapshot --tag {tag}`。");
            }

            var after = CaptureState(doc);
            var delta = ComputeStateDiff(before, after, tag);
            delta["ok"] = true;
            delta["action"] = "diff";
            return delta;
        }

        private static Dictionary<string, object> CaptureState(IModelDoc2 doc)
        {
            if (doc == null) throw new InvalidOperationException("当前没有打开的活动文档。");
            int docType = doc.GetType();
            int errCount = 0, warnCount = 0;

            var features = new List<object>();
            var mateIssues = new List<string>();
            int mateTotal = 0, mateErrorCount = 0, mateWarningCount = 0, mateSuppressed = 0;

            var feat = doc.FirstFeature() as IFeature;
            int guard = 0;
            while (feat != null && guard++ < 5000)
            {
                string fType = SwModuleHelpers.Safe(() => feat.GetTypeName2(), "");
                if (!IsNoisySystemFolder(fType))
                {
                    bool isWarn = false;
                    int errCode = SwModuleHelpers.Safe(() => feat.GetErrorCode2(out isWarn), 0);
                    if (errCode != 0)
                    {
                        if (isWarn) warnCount++;
                        else errCount++;
                    }
                    features.Add(new Dictionary<string, object>
                    {
                        ["name"] = SwModuleHelpers.Safe(() => feat.Name, ""),
                        ["type"] = fType,
                        ["errorCode"] = errCode,
                        ["warning"] = isWarn,
                        ["suppressed"] = IsFeatureSuppressed(feat)
                    });
                }

                if (string.Equals(fType, "MateGroup", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = SwModuleHelpers.Safe(() => feat.GetFirstSubFeature() as IFeature, null);
                    int mGuard = 0;
                    while (sub != null && mGuard++ < 5000)
                    {
                        mateTotal++;
                        bool mSup = IsFeatureSuppressed(sub);
                        bool mWarn = false;
                        int mErr = SwModuleHelpers.Safe(() => sub.GetErrorCode2(out mWarn), 0);
                        if (mSup) mateSuppressed++;
                        if (mErr != 0)
                        {
                            if (mWarn) mateWarningCount++;
                            else mateErrorCount++;
                            mateIssues.Add(SwModuleHelpers.Safe(() => sub.Name, ""));
                        }
                        sub = SwModuleHelpers.Safe(() => sub.GetNextSubFeature() as IFeature, null);
                    }
                }

                feat = SwModuleHelpers.Safe(() => feat.GetNextFeature() as IFeature, null);
            }

            var state = new Dictionary<string, object>
            {
                ["document"] = new Dictionary<string, object>
                {
                    ["name"] = SwModuleHelpers.Safe(() => doc.GetTitle(), ""),
                    ["type"] = SwModuleHelpers.DocTypeName(docType),
                    ["config"] = SwModuleHelpers.Safe(() => doc.ConfigurationManager?.ActiveConfiguration?.Name, ""),
                    ["rebuildErrorCount"] = errCount,
                    ["rebuildWarningCount"] = warnCount
                },
                ["features"] = features
            };

            if (docType == (int)swDocumentTypes_e.swDocASSEMBLY && doc is IAssemblyDoc assy)
            {
                state["mates"] = new Dictionary<string, object>
                {
                    ["total"] = mateTotal,
                    ["errorCount"] = mateErrorCount,
                    ["warningCount"] = mateWarningCount,
                    ["suppressed"] = mateSuppressed,
                    ["issues"] = mateIssues
                };

                var comps = new List<object>();
                if (SwModuleHelpers.Safe(() => assy.GetComponents(false) as object[], null) is object[] allComps)
                {
                    foreach (object co in allComps)
                    {
                        if (!(co is IComponent2 c)) continue;
                        double[] origin = GetComponentOriginMm(c);
                        comps.Add(new Dictionary<string, object>
                        {
                            ["name"] = SwModuleHelpers.Safe(() => c.Name2, ""),
                            ["suppressed"] = SwModuleHelpers.Safe(() => c.IsSuppressed(), false),
                            ["fixed"] = SwModuleHelpers.Safe(() => c.IsFixed(), false),
                            ["originMm"] = origin
                        });
                    }
                }
                state["components"] = comps;
            }
            else if (docType == (int)swDocumentTypes_e.swDocPART)
            {
                var mp = SwModuleHelpers.Safe(() => doc.Extension?.CreateMassProperty() as IMassProperty, null);
                if (mp != null)
                {
                    state["massG"] = R3(mp.Mass * 1000.0);
                    state["volumeMm3"] = R3(mp.Volume * 1e9);
                }
            }

            return state;
        }

        /// <summary>
        /// Pure-logic state delta calculation (unit-testable without SolidWorks).
        /// </summary>
        public static Dictionary<string, object> ComputeStateDiff(
            Dictionary<string, object> before,
            Dictionary<string, object> after,
            string sinceTag = "latest")
        {
            var beforeFeats = IndexFeatures(before);
            var afterFeats = IndexFeatures(after);

            var addedFeatures = new List<string>();
            var removedFeatures = new List<string>();
            var newErrors = new List<string>();
            var resolvedErrors = new List<string>();

            foreach (var kv in afterFeats)
            {
                if (!beforeFeats.TryGetValue(kv.Key, out var bf))
                {
                    addedFeatures.Add(kv.Key);
                    if (kv.Value.errorCode != 0) newErrors.Add($"{kv.Key}({kv.Value.errorCode})");
                }
                else
                {
                    if (bf.errorCode == 0 && kv.Value.errorCode != 0) newErrors.Add($"{kv.Key}({kv.Value.errorCode})");
                    else if (bf.errorCode != 0 && kv.Value.errorCode == 0) resolvedErrors.Add(kv.Key);
                }
            }

            foreach (var kv in beforeFeats)
            {
                if (!afterFeats.ContainsKey(kv.Key))
                {
                    removedFeatures.Add(kv.Key);
                    if (kv.Value.errorCode != 0) resolvedErrors.Add(kv.Key);
                }
            }

            var movedComponents = new List<Dictionary<string, object>>();
            var beforeComps = IndexComponents(before);
            var afterComps = IndexComponents(after);
            foreach (var kv in afterComps)
            {
                if (beforeComps.TryGetValue(kv.Key, out var bc))
                {
                    double dx = kv.Value.x - bc.x;
                    double dy = kv.Value.y - bc.y;
                    double dz = kv.Value.z - bc.z;
                    double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist >= MM_EPS)
                    {
                        movedComponents.Add(new Dictionary<string, object>
                        {
                            ["name"] = kv.Key,
                            ["deltaOriginMm"] = new[] { R3(dx), R3(dy), R3(dz) },
                            ["distanceMm"] = R3(dist)
                        });
                    }
                }
            }

            movedComponents.Sort((a, b) =>
                Convert.ToDouble(b["distanceMm"], CultureInfo.InvariantCulture)
                    .CompareTo(Convert.ToDouble(a["distanceMm"], CultureInfo.InvariantCulture)));

            var bm = before != null && before.TryGetValue("mates", out object bmo) ? bmo as Dictionary<string, object> : null;
            var am = after != null && after.TryGetValue("mates", out object amo) ? amo as Dictionary<string, object> : null;
            var mateDelta = new Dictionary<string, object>
            {
                ["totalDelta"] = (am != null ? JsonHelper.GetInt(am, "total", 0) : 0) - (bm != null ? JsonHelper.GetInt(bm, "total", 0) : 0),
                ["errorDelta"] = (am != null ? JsonHelper.GetInt(am, "errorCount", 0) : 0) - (bm != null ? JsonHelper.GetInt(bm, "errorCount", 0) : 0),
                ["warningDelta"] = (am != null ? JsonHelper.GetInt(am, "warningCount", 0) : 0) - (bm != null ? JsonHelper.GetInt(bm, "warningCount", 0) : 0)
            };

            double massDeltaG = R3(SwModuleHelpers.GetDouble(after, "massG", 0) - SwModuleHelpers.GetDouble(before, "massG", 0));
            double volumeDeltaMm3 = R3(SwModuleHelpers.GetDouble(after, "volumeMm3", 0) - SwModuleHelpers.GetDouble(before, "volumeMm3", 0));

            bool changed = addedFeatures.Count > 0 ||
                           removedFeatures.Count > 0 ||
                           newErrors.Count > 0 ||
                           resolvedErrors.Count > 0 ||
                           movedComponents.Count > 0 ||
                           JsonHelper.GetInt(mateDelta, "totalDelta", 0) != 0 ||
                           JsonHelper.GetInt(mateDelta, "errorDelta", 0) != 0 ||
                           Math.Abs(massDeltaG) >= MM_EPS ||
                           Math.Abs(volumeDeltaMm3) >= MM_EPS;

            return new Dictionary<string, object>
            {
                ["since"] = sinceTag,
                ["changed"] = changed,
                ["addedFeatures"] = CapStrings(addedFeatures, 25),
                ["removedFeatures"] = CapStrings(removedFeatures, 25),
                ["newErrors"] = CapStrings(newErrors, 25),
                ["resolvedErrors"] = CapStrings(resolvedErrors, 25),
                ["mateDelta"] = mateDelta,
                ["movedComponents"] = movedComponents.Take(25).ToList(),
                ["massDeltaG"] = massDeltaG,
                ["volumeDeltaMm3"] = volumeDeltaMm3
            };
        }

        #endregion

        #region 5. preview-grid (Compact 2x2 Composite Fallback)

        public static Dictionary<string, object> PreviewGrid(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc == null) throw new InvalidOperationException("当前没有打开的活动文档。");

            string focus = JsonHelper.GetString(args, "focus", null);
            int width = Math.Max(320, Math.Min(2560, JsonHelper.GetInt(args, "width", 960)));
            int height = Math.Max(180, Math.Min(1440, JsonHelper.GetInt(args, "height", 540)));
            int quality = Math.Max(30, Math.Min(100, JsonHelper.GetInt(args, "quality", 82)));
            string outPath = JsonHelper.GetString(args, "out", JsonHelper.GetString(args, "outputPath", null));
            if (string.IsNullOrWhiteSpace(outPath))
            {
                outPath = Path.Combine(Path.GetTempPath(), "sw_preview_grid_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".jpg");
            }
            else
            {
                outPath = Path.GetFullPath(outPath);
                string parent = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            }

            var modelView = doc.ActiveView as IModelView;
            MathTransform origOrientation = null;
            MathVector origTranslation = null;
            double origScale = 0;

            var selMgr = doc.SelectionManager as ISelectionMgr;
            var savedSelection = new List<object>();

            if (modelView != null)
            {
                origOrientation = SwModuleHelpers.Safe(() => modelView.Orientation3, null);
                origTranslation = SwModuleHelpers.Safe(() => modelView.Translation3, null);
                origScale = SwModuleHelpers.Safe(() => modelView.Scale2, 0.0);
            }

            if (selMgr != null)
            {
                int selCount = SwModuleHelpers.Safe(() => selMgr.GetSelectedObjectCount2(-1), 0);
                for (int i = 1; i <= selCount; i++)
                {
                    int idx = i;
                    object obj = SwModuleHelpers.Safe(() => selMgr.GetSelectedObject6(idx, -1), null);
                    if (obj != null) savedSelection.Add(obj);
                }
            }

            var views = new[]
            {
                (label: "ISO", swView: (int)swStandardViews_e.swIsometricView, name: "*Isometric"),
                (label: "FRONT", swView: (int)swStandardViews_e.swFrontView, name: "*Front"),
                (label: "SIDE", swView: (int)swStandardViews_e.swRightView, name: "*Right"),
                (label: "TOP", swView: (int)swStandardViews_e.swTopView, name: "*Top")
            };

            var tempFiles = new List<string>();
            var bitmaps = new Bitmap[views.Length];

            try
            {
                IComponent2 focusComp = null;
                if (!string.IsNullOrWhiteSpace(focus) && doc is IAssemblyDoc assy)
                {
                    var allComps = SwModuleHelpers.Safe(() => assy.GetComponents(false) as object[], null);
                    if (allComps != null) focusComp = FindComponent(allComps, focus);
                }

                int cellW = Math.Max(160, width / 2);
                int cellH = Math.Max(90, height / 2);

                for (int i = 0; i < views.Length; i++)
                {
                    doc.ShowNamedView2(views[i].name, views[i].swView);
                    if (focusComp != null)
                    {
                        doc.ClearSelection2(true);
                        focusComp.Select4(false, null, false);
                        doc.ViewZoomToSelection();
                    }
                    else
                    {
                        doc.ViewZoomtofit2();
                    }

                    string tmpBmp = Path.Combine(Path.GetTempPath(), $"sw_grid_{i}_{Guid.NewGuid():N}.bmp");
                    tempFiles.Add(tmpBmp);
                    if (!doc.SaveBMP(tmpBmp, cellW, cellH) || !File.Exists(tmpBmp))
                    {
                        throw new InvalidOperationException($"捕获视图 `{views[i].label}` 失败。");
                    }
                    bitmaps[i] = new Bitmap(tmpBmp);
                }

                ComposePreviewGrid(bitmaps, views.Select(v => v.label).ToArray(), width, height, outPath, quality);
            }
            finally
            {
                foreach (var bm in bitmaps)
                {
                    try { bm?.Dispose(); } catch { }
                }
                foreach (var tf in tempFiles)
                {
                    try { if (File.Exists(tf)) File.Delete(tf); } catch { }
                }

                if (modelView != null)
                {
                    try
                    {
                        if (origOrientation != null) modelView.Orientation3 = origOrientation;
                        if (origTranslation != null) modelView.Translation3 = origTranslation;
                        if (origScale > 0) modelView.Scale2 = origScale;
                    }
                    catch { }
                }

                try
                {
                    doc.ClearSelection2(true);
                    foreach (object obj in savedSelection)
                    {
                        if (obj is IComponent2 c) c.Select4(true, null, false);
                        else if (obj is IEntity e) e.Select4(true, null);
                        else if (obj is IFeature f) f.Select2(true, 0);
                    }
                }
                catch { }
            }

            var fi = new FileInfo(outPath);
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "preview-grid",
                ["path"] = outPath,
                ["width"] = width,
                ["height"] = height,
                ["sizeBytes"] = fi.Exists ? fi.Length : 0,
                ["views"] = new[] { "ISO", "FRONT", "SIDE", "TOP" }
            };
        }

        /// <summary>
        /// Pure-logic 2x2 image compositor (unit-testable without SolidWorks).
        /// Renders 4 bitmaps into a single labeled JPEG (or PNG if extension is .png).
        /// </summary>
        public static void ComposePreviewGrid(
            Bitmap[] views,
            string[] labels,
            int width,
            int height,
            string outPath,
            int jpegQuality = 82)
        {
            if (views == null || views.Length < 4)
            {
                throw new ArgumentException("ComposePreviewGrid 需要 4 张视图 Bitmap。");
            }

            int halfW = width / 2;
            int halfH = height / 2;

            using (var canvas = new Bitmap(width, height))
            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.FromArgb(24, 28, 34));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                var rects = new[]
                {
                    new Rectangle(0, 0, halfW, halfH),
                    new Rectangle(halfW, 0, width - halfW, halfH),
                    new Rectangle(0, halfH, halfW, height - halfH),
                    new Rectangle(halfW, halfH, width - halfW, height - halfH)
                };

                using (var badgeBrush = new SolidBrush(Color.FromArgb(200, 15, 23, 42)))
                using (var textBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
                using (var font = new Font("Segoe UI", Math.Max(9f, Math.Min(14f, height / 42f)), FontStyle.Bold))
                {
                    for (int i = 0; i < 4; i++)
                    {
                        var r = rects[i];
                        var src = views[i];
                        if (src != null)
                        {
                            // Preserve aspect ratio with letterbox fit inside each quadrant
                            double scale = Math.Min((double)r.Width / src.Width, (double)r.Height / src.Height);
                            int drawW = Math.Max(1, (int)Math.Round(src.Width * scale));
                            int drawH = Math.Max(1, (int)Math.Round(src.Height * scale));
                            int dx = r.X + (r.Width - drawW) / 2;
                            int dy = r.Y + (r.Height - drawH) / 2;
                            g.DrawImage(src, dx, dy, drawW, drawH);
                        }

                        string label = (labels != null && i < labels.Length) ? labels[i] : $"V{i + 1}";
                        SizeF sz = g.MeasureString(label, font);
                        int padX = 7, padY = 3;
                        var badgeRect = new Rectangle(r.X + 8, r.Y + 8, (int)Math.Ceiling(sz.Width) + padX * 2, (int)Math.Ceiling(sz.Height) + padY * 2);
                        g.FillRectangle(badgeBrush, badgeRect);
                        g.DrawString(label, font, textBrush, badgeRect.X + padX, badgeRect.Y + padY);
                    }
                }

                using (var divPen = new Pen(Color.FromArgb(220, 148, 163, 184), 2f))
                {
                    g.DrawLine(divPen, halfW, 0, halfW, height);
                    g.DrawLine(divPen, 0, halfH, width, halfH);
                }

                string ext = Path.GetExtension(outPath)?.ToLowerInvariant() ?? ".jpg";
                if (ext == ".png")
                {
                    canvas.Save(outPath, ImageFormat.Png);
                }
                else
                {
                    var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                    if (codec != null)
                    {
                        using (var ep = new EncoderParameters(1))
                        {
                            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Max(30, Math.Min(100, jpegQuality)));
                            canvas.Save(outPath, codec, ep);
                        }
                    }
                    else
                    {
                        canvas.Save(outPath, ImageFormat.Jpeg);
                    }
                }
            }
        }

        #endregion

        #region Pure-Logic Math Helpers (Unit-Testable)

        public struct AabbClearance
        {
            public double DxMm;
            public double DyMm;
            public double DzMm;
            public double GapMm;
        }

        public struct ScanMarginInput
        {
            public string Component;
            public double MinCoordMm;
            public double MaxCoordMm;
        }

        /// <summary>
        /// Computes axis-wise AABB clearances in mm (positive = gap, negative = overlap)
        /// and the Euclidean separation gap (0 when overlapping/touching).
        /// </summary>
        public static AabbClearance ComputeAabbClearance(double[] boxAMm, double[] boxBMm)
        {
            double dx = AxisGap(boxAMm[0], boxAMm[3], boxBMm[0], boxBMm[3]);
            double dy = AxisGap(boxAMm[1], boxAMm[4], boxBMm[1], boxBMm[4]);
            double dz = AxisGap(boxAMm[2], boxAMm[5], boxBMm[2], boxBMm[5]);

            double posDx = Math.Max(0.0, dx);
            double posDy = Math.Max(0.0, dy);
            double posDz = Math.Max(0.0, dz);
            double gap = Math.Sqrt(posDx * posDx + posDy * posDy + posDz * posDz);

            return new AabbClearance
            {
                DxMm = R3(dx),
                DyMm = R3(dy),
                DzMm = R3(dz),
                GapMm = R3(gap)
            };
        }

        public static double AxisGap(double minA, double maxA, double minB, double maxB)
        {
            if (maxA < minB) return minB - maxA;
            if (maxB < minA) return minA - maxB;
            return -Math.Min(maxA - minB, maxB - minA);
        }

        /// <summary>
        /// Computes vertical/normal signed margin of component bounding boxes relative to a scan plane.
        /// Positive margin = clear of plane; negative margin = straddles/intersects plane.
        /// </summary>
        public static List<Dictionary<string, object>> EvaluateScanPlaneMargins(
            IEnumerable<ScanMarginInput> inputs,
            double planeCoordMm,
            double bandMm,
            int maxItems = 15,
            bool useYKeys = true)
        {
            var list = new List<(double absMargin, Dictionary<string, object> dict)>();
            foreach (var inp in inputs)
            {
                double margin;
                if (inp.MinCoordMm > planeCoordMm) margin = inp.MinCoordMm - planeCoordMm;
                else if (inp.MaxCoordMm < planeCoordMm) margin = planeCoordMm - inp.MaxCoordMm;
                else margin = -Math.Min(inp.MaxCoordMm - planeCoordMm, planeCoordMm - inp.MinCoordMm);

                // Include items straddling the plane or within max(band*5, 100mm) of the plane
                if (margin <= Math.Max(bandMm * 5.0, 100.0))
                {
                    var d = new Dictionary<string, object>
                    {
                        ["component"] = inp.Component,
                        [useYKeys ? "topYmm" : "topMm"] = R3(inp.MaxCoordMm),
                        [useYKeys ? "bottomYmm" : "bottomMm"] = R3(inp.MinCoordMm),
                        ["marginMm"] = R3(margin)
                    };
                    list.Add((Math.Abs(margin), d));
                }
            }

            return list
                .OrderBy(x => Convert.ToDouble(x.dict["marginMm"], CultureInfo.InvariantCulture))
                .Take(maxItems)
                .Select(x => x.dict)
                .ToList();
        }

        #endregion

        #region Internal Helpers

        private static double R3(double v) => Math.Round(v, 3);
        private static double[] Vec3Mm(double xm, double ym, double zm) => new[] { R3(xm * 1000.0), R3(ym * 1000.0), R3(zm * 1000.0) };

        private static bool IsNoisySystemFolder(string typeName)
        {
            switch (typeName)
            {
                case "HistoryFolder":
                case "SensorFolder":
                case "DocsFolder":
                case "DetailCabinet":
                case "MaterialFolder":
                case "EnvFolder":
                case "CommentsFolder":
                case "FavoriteFolder":
                case "SelectionSetFolder":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsFeatureSuppressed(IFeature feat)
        {
            try
            {
                if (feat.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null) is bool[] b && b.Length > 0)
                    return b[0];
            }
            catch { }
            return false;
        }

        private static double[] GetComponentOriginMm(IComponent2 c)
        {
            var arr = SwModuleHelpers.Safe(() => c.Transform2?.ArrayData as double[], null);
            if (arr != null && arr.Length >= 12) return Vec3Mm(arr[9], arr[10], arr[11]);
            return new[] { 0.0, 0.0, 0.0 };
        }

        private static double[] GetComponentWorldBoxMm(IComponent2 c)
        {
            var b = SwModuleHelpers.Safe(() => c.GetBox(false, false) as double[], null);
            if (b != null && b.Length >= 6)
            {
                return new[]
                {
                    R3(b[0] * 1000.0), R3(b[1] * 1000.0), R3(b[2] * 1000.0),
                    R3(b[3] * 1000.0), R3(b[4] * 1000.0), R3(b[5] * 1000.0)
                };
            }
            return null;
        }

        private static Dictionary<string, object> BuildComponentPose(IComponent2 c, string name, bool isSup, bool isFix)
        {
            var pose = new Dictionary<string, object>
            {
                ["name"] = name,
                ["suppressed"] = isSup,
                ["fixed"] = isFix
            };

            var m = SwModuleHelpers.Safe(() => c.Transform2?.ArrayData as double[], null);
            if (m != null && m.Length >= 12)
            {
                pose["originMm"] = Vec3Mm(m[9], m[10], m[11]);
                pose["axes"] = new Dictionary<string, object>
                {
                    ["x"] = new[] { R3(m[0]), R3(m[1]), R3(m[2]) },
                    ["y"] = new[] { R3(m[3]), R3(m[4]), R3(m[5]) },
                    ["z"] = new[] { R3(m[6]), R3(m[7]), R3(m[8]) }
                };
            }

            var b = SwModuleHelpers.Safe(() => c.GetBox(false, false) as double[], null);
            if (b != null && b.Length >= 6)
            {
                AddBboxFields(pose, b);
            }

            return pose;
        }

        private static void AddBboxFields(Dictionary<string, object> target, double[] boxMeters)
        {
            double minX = boxMeters[0] * 1000.0, minY = boxMeters[1] * 1000.0, minZ = boxMeters[2] * 1000.0;
            double maxX = boxMeters[3] * 1000.0, maxY = boxMeters[4] * 1000.0, maxZ = boxMeters[5] * 1000.0;
            target["bboxMinMm"] = new[] { R3(minX), R3(minY), R3(minZ) };
            target["bboxMaxMm"] = new[] { R3(maxX), R3(maxY), R3(maxZ) };
            target["sizeMm"] = new[] { R3(Math.Abs(maxX - minX)), R3(Math.Abs(maxY - minY)), R3(Math.Abs(maxZ - minZ)) };
            target["centerMm"] = new[] { R3((minX + maxX) * 0.5), R3((minY + maxY) * 0.5), R3((minZ + maxZ) * 0.5) };
        }

        private static HashSet<string> GetSelectedComponentNames(IModelDoc2 doc)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selMgr = doc.SelectionManager as ISelectionMgr;
            if (selMgr == null) return set;
            int n = SwModuleHelpers.Safe(() => selMgr.GetSelectedObjectCount2(-1), 0);
            for (int i = 1; i <= n; i++)
            {
                int idx = i;
                var comp = SwModuleHelpers.Safe(() => selMgr.GetSelectedObjectsComponent4(idx, -1) as IComponent2, null)
                           ?? SwModuleHelpers.Safe(() => selMgr.GetSelectedObject6(idx, -1) as IComponent2, null);
                if (comp != null)
                {
                    string nm = SwModuleHelpers.Safe(() => comp.Name2, "");
                    if (!string.IsNullOrEmpty(nm)) set.Add(nm);
                }
            }
            return set;
        }

        private static IComponent2 FindComponent(object[] allComps, string query)
        {
            IComponent2 partial = null;
            foreach (object co in allComps)
            {
                if (!(co is IComponent2 c)) continue;
                string nm = SwModuleHelpers.Safe(() => c.Name2, "");
                if (string.Equals(nm, query, StringComparison.OrdinalIgnoreCase)) return c;
                if (partial == null && nm.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) partial = c;
            }
            return partial;
        }

        private static bool MatchesAnyFilter(string name, List<string> filters)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string f in filters)
            {
                if (string.Equals(name, f, StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static List<string> ParseStringList(Dictionary<string, object> args, string key)
        {
            var list = new List<string>();
            if (args == null || !args.TryGetValue(key, out object val) || val == null) return list;

            if (val is string s)
            {
                foreach (string part in s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string t = part.Trim();
                    if (!string.IsNullOrEmpty(t)) list.Add(t);
                }
            }
            else if (val is IEnumerable<object> en)
            {
                foreach (object item in en)
                {
                    string t = Convert.ToString(item)?.Trim();
                    if (!string.IsNullOrEmpty(t)) list.Add(t);
                }
            }
            return list;
        }

        private static double[] ParseVec3(string s)
        {
            var parts = (s ?? "0,0,0").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                throw new ArgumentException($"无效的三维坐标 `{s}`，格式应为 x,y,z（mm）。");
            }
            return new[]
            {
                double.Parse(parts[0], CultureInfo.InvariantCulture),
                double.Parse(parts[1], CultureInfo.InvariantCulture),
                double.Parse(parts[2], CultureInfo.InvariantCulture)
            };
        }

        private static string SanitizeTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "latest";
            var sb = new StringBuilder();
            foreach (char c in tag.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-') sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "latest";
        }

        private static Dictionary<string, (int errorCode, bool warning)> IndexFeatures(Dictionary<string, object> state)
        {
            var map = new Dictionary<string, (int, bool)>(StringComparer.OrdinalIgnoreCase);
            if (state != null && state.TryGetValue("features", out object fo) && fo is System.Collections.IEnumerable list && !(fo is string))
            {
                foreach (object item in list)
                {
                    var d = AsDict(item);
                    if (d != null)
                    {
                        string nm = JsonHelper.GetString(d, "name", "");
                        if (!string.IsNullOrEmpty(nm))
                        {
                            map[nm] = (JsonHelper.GetInt(d, "errorCode", 0), JsonHelper.GetBool(d, "warning", false));
                        }
                    }
                }
            }
            return map;
        }

        private static Dictionary<string, (double x, double y, double z)> IndexComponents(Dictionary<string, object> state)
        {
            var map = new Dictionary<string, (double, double, double)>(StringComparer.OrdinalIgnoreCase);
            if (state != null && state.TryGetValue("components", out object co) && co is System.Collections.IEnumerable list && !(co is string))
            {
                foreach (object item in list)
                {
                    var d = AsDict(item);
                    if (d != null)
                    {
                        string nm = JsonHelper.GetString(d, "name", "");
                        if (!string.IsNullOrEmpty(nm) && d.TryGetValue("originMm", out object origObj))
                        {
                            double[] xyz = ExtractDoubleArray(origObj);
                            if (xyz != null && xyz.Length >= 3)
                            {
                                map[nm] = (xyz[0], xyz[1], xyz[2]);
                            }
                        }
                    }
                }
            }
            return map;
        }

        private static Dictionary<string, object> AsDict(object obj)
        {
            if (obj is Dictionary<string, object> d) return d;
            if (obj is IDictionary<string, object> id) return new Dictionary<string, object>(id, StringComparer.OrdinalIgnoreCase);
            return null;
        }

        private static double[] ExtractDoubleArray(object obj)
        {
            if (obj is double[] da) return da;
            if (obj is System.Collections.IEnumerable en && !(obj is string))
            {
                var list = new List<double>();
                foreach (object x in en)
                {
                    if (double.TryParse(Convert.ToString(x, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                        list.Add(d);
                }
                return list.ToArray();
            }
            return null;
        }

        private static List<string> CapStrings(List<string> src, int max)
        {
            if (src.Count <= max) return src;
            var res = src.Take(max).ToList();
            res.Add($"+{src.Count - max} more");
            return res;
        }

        #endregion
    }
}
