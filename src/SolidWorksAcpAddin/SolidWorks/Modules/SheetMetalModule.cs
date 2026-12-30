using System;
using System.Collections.Generic;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates native SolidWorks Sheet Metal operations:
    /// Base Flange creation, Solid-to-SheetMetal conversion, and Flat-Pattern unfold/fold with blank size readout.
    /// </summary>
    internal static class SheetMetalModule
    {
        public static Dictionary<string, object> BaseFlange(IModelDoc2 doc, Dictionary<string, object> args)
        {
            if (doc.SketchManager?.ActiveSketch != null) doc.SketchManager.InsertSketch(true);

            string sketchName = JsonHelper.GetString(args, "sketch", null);
            var skFeat = !string.IsNullOrWhiteSpace(sketchName)
                ? SwModuleHelpers.FindFeature(doc, sketchName)
                : SwModuleHelpers.FindLatestSketchFeature(doc);

            if (skFeat != null)
            {
                doc.ClearSelection2(true);
                SwModuleHelpers.SelectFeatureWithMark(doc, skFeat, "SKETCH", false, 0);
            }

            double thicknessM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "thicknessMm", 1.5));
            double bendRadiusM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "bendRadiusMm", 1.5));
            double widthM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "widthMm", 50.0));
            bool reverseThick = JsonHelper.GetBool(args, "reverseThickness", false);

            var created = doc.FeatureManager.InsertSheetMetalBaseFlange2(
                thicknessM,
                reverseThick,
                bendRadiusM,
                widthM,
                0,
                false,
                (int)swEndConditions_e.swEndCondBlind,
                0,
                0,
                null,
                false,
                0,
                0.0005,
                0.0005,
                0.5,
                true,
                false,
                false,
                true);

            if (created == null)
            {
                throw new InvalidOperationException("创建钣金基体法兰失败（请确认已存在有效草图）。");
            }

            return SwModuleHelpers.Ok("sheet_metal_base", $"已创建钣金基体法兰 `{created.Name}` (板厚 {SwModuleHelpers.MToMm(thicknessM)} mm)", new Dictionary<string, object>
            {
                ["featureName"] = created.Name,
                ["thicknessMm"] = SwModuleHelpers.MToMm(thicknessM),
                ["bendRadiusMm"] = SwModuleHelpers.MToMm(bendRadiusM)
            });
        }

        public static Dictionary<string, object> Flatten(IModelDoc2 doc, Dictionary<string, object> args)
        {
            bool unfold = JsonHelper.GetBool(args, "flatten", true);
            IFeature flatFeat = null;

            var f = doc.FirstFeature() as IFeature;
            while (f != null)
            {
                if (string.Equals(SwModuleHelpers.Safe(() => f.GetTypeName2(), ""), "FlatPattern", StringComparison.OrdinalIgnoreCase))
                {
                    flatFeat = f;
                    break;
                }
                f = f.GetNextFeature() as IFeature;
            }

            if (flatFeat == null)
            {
                throw new InvalidOperationException("当前零件不包含钣金平板型式（FlatPattern）特征。");
            }

            flatFeat.SetSuppression2(
                unfold ? (int)swFeatureSuppressionAction_e.swUnSuppressFeature : (int)swFeatureSuppressionAction_e.swSuppressFeature,
                (int)swInConfigurationOpts_e.swThisConfiguration,
                null);
            doc.EditRebuild3();

            var data = new Dictionary<string, object>
            {
                ["flatPatternFeature"] = flatFeat.Name,
                ["flattened"] = unfold
            };

            if (unfold && doc is IPartDoc pd)
            {
                if (SwModuleHelpers.Safe(() => pd.GetPartBox(true) as double[], null) is double[] box && box.Length >= 6)
                {
                    data["blankBoundingBoxMm"] = new Dictionary<string, object>
                    {
                        ["dx"] = Math.Round(Math.Abs(box[3] - box[0]) * 1000.0, 3),
                        ["dy"] = Math.Round(Math.Abs(box[4] - box[1]) * 1000.0, 3),
                        ["dz"] = Math.Round(Math.Abs(box[5] - box[2]) * 1000.0, 3)
                    };
                }
            }

            return SwModuleHelpers.Ok("sheet_metal_flatten", unfold ? "钣金已展开为平板型式" : "钣金已折叠回三维状态", data);
        }
    }
}
