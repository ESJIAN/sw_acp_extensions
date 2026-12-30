using System;
using System.Collections.Generic;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates all native SolidWorks 3D Feature Modeling, Reference Geometry, and Multi-Body Direct Editing operations:
    /// Extrude (Boss/Cut/Thin), Revolve (Boss/Cut), Sweep (Profile+Path or Circular Pipe), Loft, Hole, Fillet, Chamfer,
    /// Shell, Linear/Circular Pattern, Mirror, Reference Plane/Axis/CoordinateSystem, and Multi-body Boolean Combine.
    /// </summary>
    internal static class FeatureModelingModule
    {
        private static void EnsureSketchSelected(IModelDoc2 doc, Dictionary<string, object> args)
        {
            // Close active sketch if still in edit mode so feature creation proceeds cleanly
            if (doc.SketchManager?.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            string sketchName = JsonHelper.GetString(args, "sketch", null) ?? JsonHelper.GetString(args, "sketchName", null);
            IFeature skFeat = !string.IsNullOrWhiteSpace(sketchName)
                ? SwModuleHelpers.FindFeature(doc, sketchName)
                : SwModuleHelpers.FindLatestSketchFeature(doc);

            if (skFeat != null)
            {
                doc.ClearSelection2(true);
                SwModuleHelpers.SelectFeatureWithMark(doc, skFeat, "SKETCH", false, 0);
            }
        }

        public static Dictionary<string, object> Extrude(IModelDoc2 doc, Dictionary<string, object> args)
        {
            EnsureSketchSelected(doc, args);
            var fm = doc.FeatureManager;

            bool isCut = string.Equals(JsonHelper.GetString(args, "operation", "boss"), "cut", StringComparison.OrdinalIgnoreCase)
                         || JsonHelper.GetBool(args, "isCut", false);
            double depth1M = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "depthMm", SwModuleHelpers.GetDouble(args, "depth", 10.0)));
            double depth2M = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "depth2Mm", 0.0));
            bool singleDir = depth2M <= 0;
            bool flip = JsonHelper.GetBool(args, "flip", false) || JsonHelper.GetBool(args, "reverse", false);
            int endCond1 = SwModuleHelpers.ParseEndCondition(JsonHelper.GetString(args, "endCondition", "blind"));
            int endCond2 = SwModuleHelpers.ParseEndCondition(JsonHelper.GetString(args, "endCondition2", "blind"));
            double draftDeg = SwModuleHelpers.GetDouble(args, "draftDeg", 0.0);
            bool hasDraft = Math.Abs(draftDeg) > 1e-6;
            double draftRad = SwModuleHelpers.DegToRad(Math.Abs(draftDeg));
            bool draftOutward = draftDeg < 0 || JsonHelper.GetBool(args, "draftOutward", false);
            bool merge = JsonHelper.GetBool(args, "merge", true);
            double thinMm = SwModuleHelpers.GetDouble(args, "thinThicknessMm", 0.0);

            IFeature created;
            if (isCut)
            {
                if (thinMm > 0)
                {
                    created = fm.FeatureCutThin2(
                        singleDir, false, flip, endCond1, endCond2, depth1M, depth2M,
                        hasDraft, false, draftOutward, false, draftRad, 0,
                        false, false, false, false,
                        SwModuleHelpers.MmToM(thinMm), 0, 0, 0, 0, false, 0,
                        false, true, (int)swStartConditions_e.swStartSketchPlane, 0, false);
                }
                else
                {
                    created = fm.FeatureCut4(
                        singleDir, false, flip, endCond1, endCond2, depth1M, depth2M,
                        hasDraft, false, draftOutward, false, draftRad, 0,
                        false, false, false, false, false,
                        false, true, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0, false, false);
                }
            }
            else
            {
                if (thinMm > 0)
                {
                    created = fm.FeatureExtrusionThin2(
                        singleDir, false, flip, endCond1, endCond2, depth1M, depth2M,
                        hasDraft, false, draftOutward, false, draftRad, 0,
                        false, false, false, false, merge,
                        SwModuleHelpers.MmToM(thinMm), 0, 0, 0, 0, false, 0,
                        false, true, (int)swStartConditions_e.swStartSketchPlane, 0, false);
                }
                else
                {
                    created = fm.FeatureExtrusion3(
                        singleDir, false, flip, endCond1, endCond2, depth1M, depth2M,
                        hasDraft, false, draftOutward, false, draftRad, 0,
                        false, false, false, false, merge,
                        false, true, (int)swStartConditions_e.swStartSketchPlane, 0, false);
                }
            }

            if (created == null)
            {
                throw new InvalidOperationException($"创建{(isCut ? "切除拉伸" : "凸台拉伸")}失败（请确认草图轮廓闭合，或对于开环草图指定 thinThicknessMm）。");
            }

            string newName = JsonHelper.GetString(args, "name", null);
            if (!string.IsNullOrWhiteSpace(newName)) { try { created.Name = newName; } catch { } }

            doc.ViewZoomtofit2();
            return SwModuleHelpers.Ok("feature_extrude", $"已创建{(isCut ? "切除拉伸" : "凸台拉伸")}特征 `{created.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = created.Name,
                ["operation"] = isCut ? "cut" : "boss"
            });
        }

        public static Dictionary<string, object> Revolve(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc.SketchManager?.ActiveSketch != null) doc.SketchManager.InsertSketch(true);

            string sketchName = JsonHelper.GetString(args, "sketch", null);
            string axisName = JsonHelper.GetString(args, "axis", null);
            var skFeat = !string.IsNullOrWhiteSpace(sketchName)
                ? SwModuleHelpers.FindFeature(doc, sketchName)
                : SwModuleHelpers.FindLatestSketchFeature(doc);

            if (skFeat == null) throw new InvalidOperationException("未找到用于旋转特征的草图。");

            doc.ClearSelection2(true);
            // Mark 0 for profile sketch (if sketch contains a single centerline, SolidWorks auto-detects it as axis;
            // if an explicit axis feature is named, select axis with Mark 4 or 16).
            SwModuleHelpers.SelectFeatureWithMark(doc, skFeat, "SKETCH", false, 0);
            if (!string.IsNullOrWhiteSpace(axisName))
            {
                var axisFeat = SwModuleHelpers.FindFeature(doc, axisName);
                if (axisFeat != null)
                {
                    SwModuleHelpers.SelectFeatureWithMark(doc, axisFeat, "AXIS", true, 16);
                }
            }

            bool isCut = string.Equals(JsonHelper.GetString(args, "operation", "boss"), "cut", StringComparison.OrdinalIgnoreCase)
                         || JsonHelper.GetBool(args, "isCut", false);
            double angleRad = SwModuleHelpers.DegToRad(SwModuleHelpers.GetDouble(args, "angleDeg", 360.0));
            bool reverse = JsonHelper.GetBool(args, "reverse", false);
            bool midPlane = JsonHelper.GetBool(args, "midPlane", false);
            double thinMm = SwModuleHelpers.GetDouble(args, "thinThicknessMm", 0.0);
            bool merge = JsonHelper.GetBool(args, "merge", true);

            int dir1Type = midPlane ? (int)swEndConditions_e.swEndCondMidPlane : (int)swEndConditions_e.swEndCondBlind;
            var created = doc.FeatureManager.FeatureRevolve2(
                true, true, thinMm > 0, isCut, reverse, false,
                dir1Type, 0, angleRad, 0, false, false, 0, 0,
                0, SwModuleHelpers.MmToM(thinMm), 0, merge, false, true);

            if (created == null)
            {
                throw new InvalidOperationException("创建旋转特征失败（请确认草图中包含一条中心线作为旋转轴，或显式传入 axis 基准轴名称）。");
            }

            string newName = JsonHelper.GetString(args, "name", null);
            if (!string.IsNullOrWhiteSpace(newName)) { try { created.Name = newName; } catch { } }

            return SwModuleHelpers.Ok("feature_revolve", $"已创建{(isCut ? "旋转切除" : "旋转凸台")}特征 `{created.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = created.Name
            });
        }

        public static Dictionary<string, object> Sweep(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc.SketchManager?.ActiveSketch != null) doc.SketchManager.InsertSketch(true);

            string profileName = JsonHelper.GetString(args, "profileSketch", null);
            string pathName = JsonHelper.GetString(args, "pathSketch", null);
            double circularDiaMm = SwModuleHelpers.GetDouble(args, "circularDiameterMm", 0.0);
            bool isCut = string.Equals(JsonHelper.GetString(args, "operation", "boss"), "cut", StringComparison.OrdinalIgnoreCase)
                         || JsonHelper.GetBool(args, "isCut", false);

            var pathFeat = SwModuleHelpers.FindFeature(doc, pathName);
            if (pathFeat == null) throw new InvalidOperationException($"未找到扫描路径草图 `{pathName}`。");

            doc.ClearSelection2(true);
            bool useCircular = circularDiaMm > 0;
            if (!useCircular)
            {
                var profFeat = SwModuleHelpers.FindFeature(doc, profileName);
                if (profFeat == null) throw new InvalidOperationException($"未找到扫描轮廓草图 `{profileName}`（或传入 circularDiameterMm 使用圆形截面扫描）。");
                SwModuleHelpers.SelectFeatureWithMark(doc, profFeat, "SKETCH", false, 1);
                SwModuleHelpers.SelectFeatureWithMark(doc, pathFeat, "SKETCH", true, 4);
            }
            else
            {
                SwModuleHelpers.SelectFeatureWithMark(doc, pathFeat, "SKETCH", false, 4);
            }

            double thinMm = SwModuleHelpers.GetDouble(args, "thinThicknessMm", 0.0);
            IFeature created = isCut
                ? doc.FeatureManager.InsertCutSwept5(
                    false, true, 0, false, false, 0, 0,
                    thinMm > 0, SwModuleHelpers.MmToM(thinMm), 0, 0, 0,
                    false, true, 0, true, false, false, false,
                    useCircular, SwModuleHelpers.MmToM(circularDiaMm), 0)
                : doc.FeatureManager.InsertProtrusionSwept4(
                    false, true, 0, false, false, 0, 0,
                    thinMm > 0, SwModuleHelpers.MmToM(thinMm), 0, 0, 0,
                    true, false, true, 0, true,
                    useCircular, SwModuleHelpers.MmToM(circularDiaMm), 0);

            if (created == null) throw new InvalidOperationException("创建扫描特征失败。");

            return SwModuleHelpers.Ok("feature_sweep", $"已创建扫描特征 `{created.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = created.Name
            });
        }

        public static Dictionary<string, object> Loft(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc.SketchManager?.ActiveSketch != null) doc.SketchManager.InsertSketch(true);
            var rawProfiles = JsonHelper.GetList(args, "profiles");
            if (rawProfiles == null || rawProfiles.Count < 2)
            {
                throw new InvalidOperationException("放样特征至少需要提供 2 个截面草图名称（profiles: [\"草图1\", \"草图2\"]）。");
            }

            doc.ClearSelection2(true);
            bool first = true;
            foreach (object p in rawProfiles)
            {
                string skName = Convert.ToString(p ?? "");
                var f = SwModuleHelpers.FindFeature(doc, skName);
                if (f == null) throw new InvalidOperationException($"未找到放样截面草图 `{skName}`。");
                SwModuleHelpers.SelectFeatureWithMark(doc, f, "SKETCH", !first, 1);
                first = false;
            }

            bool closed = JsonHelper.GetBool(args, "closed", false);
            bool isCut = string.Equals(JsonHelper.GetString(args, "operation", "boss"), "cut", StringComparison.OrdinalIgnoreCase);

            IFeature created = isCut
                ? doc.FeatureManager.InsertCutBlend(closed, true, true, 1.0, 0, 0, false, 0, 0, 0, false, true)
                : doc.FeatureManager.InsertProtrusionBlend2(closed, true, true, 1.0, 0, 0, 0, 0, false, false, false, 0, 0, 0, true, false, true, 0);

            if (created == null) throw new InvalidOperationException("创建放样特征失败。");

            return SwModuleHelpers.Ok("feature_loft", $"已创建放样特征 `{created.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = created.Name
            });
        }

        public static Dictionary<string, object> Hole(IModelDoc2 doc, Dictionary<string, object> args)
        {
            double diaMm = SwModuleHelpers.GetDouble(args, "diameterMm", 5.0);
            double depthMm = SwModuleHelpers.GetDouble(args, "depthMm", 20.0);
            bool throughAll = JsonHelper.GetBool(args, "throughAll", true);
            string planeSpec = JsonHelper.GetString(args, "plane", "selected_face");

            // Draw circle sketch on target face/plane and execute cut extrusion (works reliably on any planar face & supports multi-hole batch!)
            var points = JsonHelper.GetList(args, "points");
            var entities = new List<object>();

            if (points != null && points.Count > 0)
            {
                foreach (object ptObj in points)
                {
                    if (ptObj is IDictionary<string, object> pd)
                    {
                        entities.Add(new Dictionary<string, object>
                        {
                            ["type"] = "circle",
                            ["cx"] = SwModuleHelpers.GetDouble(pd, "x"),
                            ["cy"] = SwModuleHelpers.GetDouble(pd, "y"),
                            ["diameter"] = diaMm
                        });
                    }
                    else
                    {
                        var arr = JsonHelper.ToObjectList(ptObj);
                        if (arr != null && arr.Count >= 2)
                        {
                            entities.Add(new Dictionary<string, object>
                            {
                                ["type"] = "circle",
                                ["cx"] = Convert.ToDouble(arr[0]),
                                ["cy"] = Convert.ToDouble(arr[1]),
                                ["diameter"] = diaMm
                            });
                        }
                    }
                }
            }
            else
            {
                entities.Add(new Dictionary<string, object>
                {
                    ["type"] = "circle",
                    ["cx"] = SwModuleHelpers.GetDouble(args, "x", 0),
                    ["cy"] = SwModuleHelpers.GetDouble(args, "y", 0),
                    ["diameter"] = diaMm
                });
            }

            var skRes = SketchModule.SketchCreate(doc, new Dictionary<string, object>
            {
                ["plane"] = planeSpec,
                ["entities"] = entities
            });
            string skName = Convert.ToString(((Dictionary<string, object>)skRes["data"])["sketchName"]);

            var cutRes = Extrude(doc, new Dictionary<string, object>
            {
                ["sketch"] = skName,
                ["operation"] = "cut",
                ["endCondition"] = throughAll ? "through_all" : "blind",
                ["depthMm"] = depthMm,
                ["name"] = JsonHelper.GetString(args, "name", null)
            });

            return SwModuleHelpers.Ok("feature_hole", $"已创建 {entities.Count} 个 Ø{diaMm}mm 孔特征", (Dictionary<string, object>)cutRes["data"]);
        }

        public static Dictionary<string, object> Fillet(IModelDoc2 doc, Dictionary<string, object> args)
        {
            double radiusM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "radiusMm", 2.0));
            string allEdgesFeat = JsonHelper.GetString(args, "allEdgesOfFeature", null);

            if (!string.IsNullOrWhiteSpace(allEdgesFeat))
            {
                SelectAllEdgesOfFeature(doc, allEdgesFeat);
            }

            var selMgr = doc.SelectionManager as ISelectionMgr;
            if (selMgr == null || selMgr.GetSelectedObjectCount2(-1) == 0)
            {
                throw new InvalidOperationException("请先在模型中选中需要倒圆角的边线/面，或指定 allEdgesOfFeature 特征名称。");
            }

            int opts = (int)swFeatureFilletOptions_e.swFeatureFilletUniformRadius |
                       (int)swFeatureFilletOptions_e.swFeatureFilletPropagate;
            var created = doc.FeatureManager.FeatureFillet3(
                opts, radiusM, 0, 0, (int)swFeatureFilletType_e.swFeatureFilletType_Simple,
                (int)swFilletOverFlowType_e.swFilletOverFlowType_Default, 0,
                null, null, null, null, null, null, null) as IFeature;

            if (created == null)
            {
                throw new InvalidOperationException($"创建 R{SwModuleHelpers.MToMm(radiusM)}mm 圆角失败（可能半径过大导致几何自交）。");
            }

            return SwModuleHelpers.Ok("feature_fillet", $"已创建圆角特征 `{created.Name}` (R={SwModuleHelpers.MToMm(radiusM)}mm)", new Dictionary<string, object>
            {
                ["featureName"] = created.Name
            });
        }

        public static Dictionary<string, object> Chamfer(IModelDoc2 doc, Dictionary<string, object> args)
        {
            double dist1M = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "distanceMm", 1.0));
            double angleRad = SwModuleHelpers.DegToRad(SwModuleHelpers.GetDouble(args, "angleDeg", 45.0));
            double dist2Mm = SwModuleHelpers.GetDouble(args, "distance2Mm", 0.0);
            string allEdgesFeat = JsonHelper.GetString(args, "allEdgesOfFeature", null);

            if (!string.IsNullOrWhiteSpace(allEdgesFeat))
            {
                SelectAllEdgesOfFeature(doc, allEdgesFeat);
            }

            var selMgr = doc.SelectionManager as ISelectionMgr;
            if (selMgr == null || selMgr.GetSelectedObjectCount2(-1) == 0)
            {
                throw new InvalidOperationException("请先选中需要倒角的边线/面，或指定 allEdgesOfFeature 特征名称。");
            }

            int chamferType = dist2Mm > 0
                ? (int)swChamferType_e.swChamferDistanceDistance
                : (int)swChamferType_e.swChamferAngleDistance;

            var created = doc.FeatureManager.InsertFeatureChamfer(
                (int)swFeatureChamferOption_e.swFeatureChamferTangentPropagation,
                chamferType,
                dist1M,
                angleRad,
                SwModuleHelpers.MmToM(dist2Mm),
                0, 0, 0);

            if (created == null)
            {
                throw new InvalidOperationException("创建倒角特征失败（可能倒角距离过大）。");
            }

            return SwModuleHelpers.Ok("feature_chamfer", $"已创建倒角特征 `{created.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = created.Name
            });
        }

        public static Dictionary<string, object> Shell(IModelDoc2 doc, Dictionary<string, object> args)
        {
            double thicknessM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "thicknessMm", 2.0));
            bool outward = JsonHelper.GetBool(args, "outward", false);
            doc.InsertFeatureShell(thicknessM, outward);
            doc.EditRebuild3();

            return SwModuleHelpers.Ok("feature_shell", $"已按当前选中开口面执行抽壳（壁厚 {SwModuleHelpers.MToMm(thicknessM)} mm）", new Dictionary<string, object>
            {
                ["thicknessMm"] = SwModuleHelpers.MToMm(thicknessM),
                ["outward"] = outward
            });
        }

        public static Dictionary<string, object> Pattern(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string kind = (JsonHelper.GetString(args, "kind", "linear") ?? "linear").Trim().ToLowerInvariant();
            string featName = JsonHelper.GetString(args, "featureName", "");
            string dir1Entity = JsonHelper.GetString(args, "direction1", null);
            string dir2Entity = JsonHelper.GetString(args, "direction2", null);

            if (!string.IsNullOrWhiteSpace(featName))
            {
                var seed = SwModuleHelpers.FindFeature(doc, featName);
                if (seed == null) throw new InvalidOperationException($"未找到要阵列的源特征 `{featName}`。");
                doc.ClearSelection2(true);
                SwModuleHelpers.SelectFeatureWithMark(doc, seed, "BODYFEATURE", false, 4);
            }

            if (!string.IsNullOrWhiteSpace(dir1Entity))
            {
                var d1 = SwModuleHelpers.FindFeature(doc, dir1Entity);
                if (d1 != null) SwModuleHelpers.SelectFeatureWithMark(doc, d1, "AXIS", true, 1);
                else doc.Extension.SelectByID2(dir1Entity, "EDGE", 0, 0, 0, true, 1, null, 0);
            }

            if (!string.IsNullOrWhiteSpace(dir2Entity))
            {
                var d2 = SwModuleHelpers.FindFeature(doc, dir2Entity);
                if (d2 != null) SwModuleHelpers.SelectFeatureWithMark(doc, d2, "AXIS", true, 2);
                else doc.Extension.SelectByID2(dir2Entity, "EDGE", 0, 0, 0, true, 2, null, 0);
            }

            IFeature created;
            if (kind == "circular")
            {
                int count = Math.Max(2, JsonHelper.GetInt(args, "count", JsonHelper.GetInt(args, "count1", 4)));
                double angleRad = SwModuleHelpers.DegToRad(SwModuleHelpers.GetDouble(args, "angleDeg", 360.0));
                bool equalSpacing = JsonHelper.GetBool(args, "equalSpacing", true);
                bool flip = JsonHelper.GetBool(args, "flip", false);
                created = doc.FeatureManager.FeatureCircularPattern4(count, angleRad, flip, "NULL", false, equalSpacing, false);
            }
            else
            {
                int n1 = Math.Max(1, JsonHelper.GetInt(args, "count1", JsonHelper.GetInt(args, "count", 2)));
                double s1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "spacing1Mm", SwModuleHelpers.GetDouble(args, "spacingMm", 20.0)));
                int n2 = Math.Max(1, JsonHelper.GetInt(args, "count2", 1));
                double s2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "spacing2Mm", 20.0));
                bool flip1 = JsonHelper.GetBool(args, "flip1", false);
                bool flip2 = JsonHelper.GetBool(args, "flip2", false);
                created = doc.FeatureManager.FeatureLinearPattern4(
                    n1, s1, n2, s2, flip1, flip2, "NULL", "NULL",
                    false, false, false, false, true, true, false, false, false, false, 0, 0);
            }

            if (created == null)
            {
                throw new InvalidOperationException($"创建 {kind} 阵列失败（请确认已指定/选中源特征及方向轴/边线，Mark: 特征=4, 方向1=1, 方向2=2）。");
            }

            return SwModuleHelpers.Ok("feature_pattern", $"已创建阵列特征 `{created.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = created.Name,
                ["kind"] = kind
            });
        }

        public static Dictionary<string, object> Mirror(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string mirrorPlane = JsonHelper.GetString(args, "mirrorPlane", "right");
            bool mirrorBody = JsonHelper.GetBool(args, "mirrorBody", false);
            var featNames = JsonHelper.GetList(args, "features");

            doc.ClearSelection2(true);
            if (!SwModuleHelpers.SelectPlaneOrFace(doc, mirrorPlane, false, 2))
            {
                throw new InvalidOperationException($"无法选中镜像基准面 `{mirrorPlane}`。");
            }

            if (!mirrorBody && featNames != null)
            {
                foreach (object fn in featNames)
                {
                    var f = SwModuleHelpers.FindFeature(doc, Convert.ToString(fn ?? ""));
                    if (f != null) SwModuleHelpers.SelectFeatureWithMark(doc, f, "BODYFEATURE", true, 1);
                }
            }
            else if (mirrorBody && doc is IPartDoc pd)
            {
                if (pd.GetBodies2((int)swBodyType_e.swSolidBody, true) is object[] bodies && bodies.Length > 0 && bodies[0] is IBody2 b)
                {
                    b.Select2(true, null);
                }
            }

            var created = doc.FeatureManager.InsertMirrorFeature2(mirrorBody, false, true, false, 0);
            if (created == null)
            {
                throw new InvalidOperationException("创建镜像特征失败（请确认已选择镜像基准面及要镜像的特征或实体）。");
            }

            return SwModuleHelpers.Ok("feature_mirror", $"已创建镜像特征 `{created.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = created.Name
            });
        }

        public static Dictionary<string, object> RefGeometry(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string kind = (JsonHelper.GetString(args, "kind", "plane") ?? "plane").Trim().ToLowerInvariant();
            string customName = JsonHelper.GetString(args, "name", null);

            switch (kind)
            {
                case "plane":
                {
                    string basePlane = JsonHelper.GetString(args, "basePlane", "front");
                    double offsetM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "offsetMm", 20.0));
                    bool flip = JsonHelper.GetBool(args, "flip", false);

                    if (!SwModuleHelpers.SelectPlaneOrFace(doc, basePlane, false, 0))
                    {
                        throw new InvalidOperationException($"无法选中参考面 `{basePlane}`。");
                    }

                    int constraint = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance
                                     | (flip ? (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip : 0);
                    var planeFeat = doc.FeatureManager.InsertRefPlane(constraint, Math.Abs(offsetM), 0, 0, 0, 0) as IFeature;
                    if (planeFeat == null) throw new InvalidOperationException("创建偏移基准面失败。");
                    if (!string.IsNullOrWhiteSpace(customName)) { try { planeFeat.Name = customName; } catch { } }

                    return SwModuleHelpers.Ok("ref_geometry", $"已创建参考基准面 `{planeFeat.Name}`", new Dictionary<string, object>
                    {
                        ["featureName"] = planeFeat.Name,
                        ["kind"] = "plane"
                    });
                }

                case "axis":
                {
                    string p1 = JsonHelper.GetString(args, "plane1", null);
                    string p2 = JsonHelper.GetString(args, "plane2", null);
                    if (!string.IsNullOrWhiteSpace(p1) && !string.IsNullOrWhiteSpace(p2))
                    {
                        SwModuleHelpers.SelectPlaneOrFace(doc, p1, false, 0);
                        SwModuleHelpers.SelectPlaneOrFace(doc, p2, true, 0);
                    }
                    bool ok = doc.InsertAxis2(true);
                    if (!ok) throw new InvalidOperationException("创建基准轴失败（请先选中两个相交平面或一个圆柱面）。");
                    return SwModuleHelpers.Ok("ref_geometry", "已创建参考基准轴", new Dictionary<string, object> { ["kind"] = "axis" });
                }

                case "coordsys":
                {
                    double dx = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "xMm", 0));
                    double dy = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "yMm", 0));
                    double dz = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "zMm", 0));
                    double rx = SwModuleHelpers.DegToRad(SwModuleHelpers.GetDouble(args, "rotXDeg", 0));
                    double ry = SwModuleHelpers.DegToRad(SwModuleHelpers.GetDouble(args, "rotYDeg", 0));
                    double rz = SwModuleHelpers.DegToRad(SwModuleHelpers.GetDouble(args, "rotZDeg", 0));
                    var cs = doc.FeatureManager.CreateCoordinateSystemUsingNumericalValues(
                        true, dx, dy, dz,
                        Math.Abs(rx) + Math.Abs(ry) + Math.Abs(rz) > 1e-6, rx, ry, rz);
                    if (cs == null) throw new InvalidOperationException("创建参考坐标系失败。");
                    if (!string.IsNullOrWhiteSpace(customName)) { try { cs.Name = customName; } catch { } }
                    return SwModuleHelpers.Ok("ref_geometry", $"已创建参考坐标系 `{cs.Name}`", new Dictionary<string, object>
                    {
                        ["featureName"] = cs.Name,
                        ["kind"] = "coordsys"
                    });
                }

                default:
                    throw new InvalidOperationException($"不支持的参考几何体类型 `{kind}`（支持 plane, axis, coordsys）。");
            }
        }

        public static Dictionary<string, object> BodyCombine(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (!(doc is IPartDoc pd)) throw new InvalidOperationException("body_combine 仅适用于零件文档。");
            var bodies = pd.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null || bodies.Length < 2)
            {
                throw new InvalidOperationException("当前零件中实体数量不足 2 个，无法执行组合布尔运算。");
            }

            string op = (JsonHelper.GetString(args, "operation", "add") ?? "add").Trim().ToLowerInvariant();
            int swOp;
            switch (op)
            {
                case "subtract": swOp = (int)swBodyOperationType_e.SWBODYCUT; break;
                case "common":
                case "intersect": swOp = (int)swBodyOperationType_e.SWBODYINTERSECT; break;
                default: swOp = (int)swBodyOperationType_e.SWBODYADD; break;
            }

            var mainBody = bodies[0] as Body2;
            var toolBodies = new Body2[bodies.Length - 1];
            for (int i = 1; i < bodies.Length; i++) toolBodies[i - 1] = bodies[i] as Body2;

            var feat = doc.FeatureManager.InsertCombineFeature(swOp, mainBody, toolBodies);
            if (feat == null) throw new InvalidOperationException($"多实体布尔运算 `{op}` 失败（实体间可能不相交）。");

            return SwModuleHelpers.Ok("body_combine", $"多实体布尔运算 `{op}` 完成，生成特征 `{feat.Name}`", new Dictionary<string, object>
            {
                ["featureName"] = feat.Name,
                ["operation"] = op
            });
        }

        private static void SelectAllEdgesOfFeature(IModelDoc2 doc, string featureName)
        {
            var feat = SwModuleHelpers.FindFeature(doc, featureName);
            if (feat == null) throw new InvalidOperationException($"未找到特征 `{featureName}`。");
            doc.ClearSelection2(true);

            var seenEdges = new HashSet<IEdge>();
            if (feat.GetFaces() is object[] faces)
            {
                foreach (object fo in faces)
                {
                    if (fo is IFace2 face && face.GetEdges() is object[] edges)
                    {
                        foreach (object eo in edges)
                        {
                            if (eo is IEdge edge && seenEdges.Add(edge) && edge is IEntity ent)
                            {
                                ent.Select4(true, null);
                            }
                        }
                    }
                }
            }
        }
    }
}
