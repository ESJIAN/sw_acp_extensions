using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    internal static class SwModuleHelpers
    {
        public static double MmToM(double mm) => mm / 1000.0;
        public static double MToMm(double m) => m * 1000.0;
        public static double DegToRad(double deg) => deg * (Math.PI / 180.0);
        public static double RadToDeg(double rad) => rad * (180.0 / Math.PI);

        public static Dictionary<string, object> Ok(string action, string message, Dictionary<string, object> data = null)
        {
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = action,
                ["message"] = message,
                ["data"] = data ?? new Dictionary<string, object>()
            };
        }

        public static Dictionary<string, object> Fail(string action, string error)
        {
            return new Dictionary<string, object>
            {
                ["ok"] = false,
                ["action"] = action,
                ["error"] = error ?? "操作失败"
            };
        }

        public static double GetDouble(IDictionary<string, object> dict, string key, double defaultValue = 0.0)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null)
            {
                return defaultValue;
            }
            if (val is double d) return d;
            if (val is float f) return f;
            if (val is int i) return i;
            if (val is long l) return l;
            if (double.TryParse(Convert.ToString(val), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                return parsed;
            }
            return defaultValue;
        }

        public static T Safe<T>(Func<T> fn, T fallback = default(T))
        {
            try { return fn(); }
            catch { return fallback; }
        }

        public static string DocTypeName(int dt)
        {
            switch ((swDocumentTypes_e)dt)
            {
                case swDocumentTypes_e.swDocPART: return "Part";
                case swDocumentTypes_e.swDocASSEMBLY: return "Assembly";
                case swDocumentTypes_e.swDocDRAWING: return "Drawing";
                default: return "None";
            }
        }

        /// <summary>
        /// Guarantees that interactive SOLIDWORKS File -> New / Open dialogs remain visible
        /// after any temporary background DocumentVisible(false, ...) call or macro execution.
        /// </summary>
        public static void RestoreDocumentVisibility(ISldWorks swApp)
        {
            if (swApp == null) return;
            try { swApp.DocumentVisible(true, (int)swDocumentTypes_e.swDocPART); } catch { }
            try { swApp.DocumentVisible(true, (int)swDocumentTypes_e.swDocASSEMBLY); } catch { }
            try { swApp.DocumentVisible(true, (int)swDocumentTypes_e.swDocDRAWING); } catch { }
        }

        public static bool GetBoolAny(IDictionary<string, object> dict, bool defaultValue, params string[] keys)
        {
            if (dict == null || keys == null) return defaultValue;
            foreach (string k in keys)
            {
                if (dict.ContainsKey(k))
                {
                    return JsonHelper.GetBool(dict, k, defaultValue);
                }
            }
            return defaultValue;
        }

        public static List<IModelDoc2> GetOpenDocumentsSafe(ISldWorks swApp)
        {
            var docs = new List<IModelDoc2>();
            if (swApp == null) return docs;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Safe(() => swApp.GetDocuments() as object[], null) is object[] arr)
            {
                foreach (object o in arr)
                {
                    if (o is IModelDoc2 d)
                    {
                        string key = Safe(() => d.GetPathName(), "");
                        if (string.IsNullOrEmpty(key)) key = Safe(() => d.GetTitle(), "");
                        if (string.IsNullOrEmpty(key) || seen.Add(key))
                        {
                            docs.Add(d);
                        }
                    }
                }
            }
            return docs;
        }

        public static int GetOpenModelWindowCount(ISldWorks swApp)
        {
            if (swApp == null) return 0;
            try
            {
                var frame = swApp.Frame() as IFrame;
                if (frame?.ModelWindows is object[] wins)
                {
                    return wins.Length;
                }
            }
            catch { }
            return GetOpenDocumentsSafe(swApp).Count;
        }

        /// <summary>
        /// Language-agnostic plane selector: supports "front"/"top"/"right", Chinese ("前视基准面"/"上视基准面"/"右视基准面"),
        /// English ("Front Plane"/"Top Plane"/"Right Plane"), exact feature name, or "selected" (already selected planar face/plane).
        /// </summary>
        public static bool SelectPlaneOrFace(IModelDoc2 doc, string planeSpec, bool append = false, int mark = 0)
        {
            if (doc == null) return false;
            var selMgr = doc.SelectionManager as ISelectionMgr;

            if (string.IsNullOrWhiteSpace(planeSpec) ||
                string.Equals(planeSpec, "selected", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(planeSpec, "selected_face", StringComparison.OrdinalIgnoreCase))
            {
                if (selMgr != null && selMgr.GetSelectedObjectCount2(-1) > 0)
                {
                    return true;
                }
                planeSpec = "front";
            }

            string key = planeSpec.Trim();
            int ordinalRefPlane = 0;
            if (key.Equals("front", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("xy", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("前视", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("前视基准面", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Front Plane", StringComparison.OrdinalIgnoreCase))
            {
                ordinalRefPlane = 1;
            }
            else if (key.Equals("top", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("xz", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("上视", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("上视基准面", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("Top Plane", StringComparison.OrdinalIgnoreCase))
            {
                ordinalRefPlane = 2;
            }
            else if (key.Equals("right", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("yz", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("右视", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("右视基准面", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("Right Plane", StringComparison.OrdinalIgnoreCase))
            {
                ordinalRefPlane = 3;
            }

            // 1. Exact feature match or N-th RefPlane walk (100% template-language independent!)
            int refPlaneSeen = 0;
            var feat = doc.FirstFeature() as IFeature;
            while (feat != null)
            {
                string fType = Safe(() => feat.GetTypeName2(), "");
                string fName = Safe(() => feat.Name, "");

                if (string.Equals(fName, key, StringComparison.OrdinalIgnoreCase))
                {
                    if (!append) doc.ClearSelection2(true);
                    return SelectFeatureWithMark(doc, feat, "PLANE", append, mark);
                }

                if (ordinalRefPlane > 0 && string.Equals(fType, "RefPlane", StringComparison.OrdinalIgnoreCase))
                {
                    refPlaneSeen++;
                    if (refPlaneSeen == ordinalRefPlane)
                    {
                        if (!append) doc.ClearSelection2(true);
                        return SelectFeatureWithMark(doc, feat, "PLANE", append, mark);
                    }
                }
                feat = feat.GetNextFeature() as IFeature;
            }

            return doc.Extension != null && doc.Extension.SelectByID2(key, "PLANE", 0, 0, 0, append, mark, null, 0);
        }

        public static bool SelectFeatureWithMark(IModelDoc2 doc, IFeature feat, string fallbackIdType, bool append, int mark)
        {
            if (feat == null) return false;
            if (mark == 0)
            {
                return feat.Select2(append, 0);
            }
            if (doc?.Extension != null && !string.IsNullOrEmpty(feat.Name))
            {
                string t = fallbackIdType ?? "BODYFEATURE";
                if (doc.Extension.SelectByID2(feat.Name, t, 0, 0, 0, append, mark, null, 0))
                {
                    return true;
                }
            }
            return feat.Select2(append, mark);
        }

        public static IFeature FindFeature(IModelDoc2 doc, string name, string persistRef = null)
        {
            if (doc == null) return null;

            if (!string.IsNullOrWhiteSpace(persistRef))
            {
                try
                {
                    byte[] pid = Convert.FromBase64String(persistRef);
                    if (doc.Extension?.GetObjectByPersistReference3(pid, out int _) is IFeature pf)
                    {
                        return pf;
                    }
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(name)) return null;

            var f = doc.FirstFeature() as IFeature;
            while (f != null)
            {
                if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return f;
                }
                var sub = Safe(() => f.GetFirstSubFeature() as IFeature, null);
                while (sub != null)
                {
                    if (string.Equals(sub.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return sub;
                    }
                    sub = Safe(() => sub.GetNextSubFeature() as IFeature, null);
                }
                f = f.GetNextFeature() as IFeature;
            }
            return null;
        }

        public static IFeature FindLatestSketchFeature(IModelDoc2 doc)
        {
            IFeature lastSketch = null;
            var f = doc?.FirstFeature() as IFeature;
            while (f != null)
            {
                string tn = Safe(() => f.GetTypeName2(), "");
                if (tn == "ProfileFeature" || tn == "3DProfileFeature")
                {
                    lastSketch = f;
                }
                f = f.GetNextFeature() as IFeature;
            }
            return lastSketch;
        }

        public static int ParseEndCondition(string cond)
        {
            string c = (cond ?? "blind").Trim().ToLowerInvariant().Replace('-', '_');
            switch (c)
            {
                case "through_all": return (int)swEndConditions_e.swEndCondThroughAll;
                case "through_all_both": return (int)swEndConditions_e.swEndCondThroughAllBoth;
                case "up_to_next": return (int)swEndConditions_e.swEndCondUpToNext;
                case "up_to_vertex": return (int)swEndConditions_e.swEndCondUpToVertex;
                case "up_to_surface": return (int)swEndConditions_e.swEndCondUpToSurface;
                case "offset_from_surface": return (int)swEndConditions_e.swEndCondOffsetFromSurface;
                case "up_to_body": return (int)swEndConditions_e.swEndCondUpToBody;
                case "mid_plane":
                case "midplane": return (int)swEndConditions_e.swEndCondMidPlane;
                default: return (int)swEndConditions_e.swEndCondBlind;
            }
        }

        public static string ResolveDefaultTemplate(ISldWorks swApp, swUserPreferenceStringValue_e pref, string extFilter)
        {
            string tpl = Safe(() => swApp.GetUserPreferenceStringValue((int)pref), "");
            if (!string.IsNullOrWhiteSpace(tpl) && File.Exists(tpl)) return tpl;

            string folders = Safe(() => swApp.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsDocumentTemplates), "");
            foreach (string folder in (folders ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    if (Directory.Exists(folder))
                    {
                        var files = Directory.GetFiles(folder, "*." + extFilter.TrimStart('.'));
                        if (files.Length > 0) return files[0];
                    }
                }
                catch { }
            }

            if (Directory.Exists(@"C:\ProgramData\SOLIDWORKS"))
            {
                try
                {
                    var found = Directory.GetFiles(@"C:\ProgramData\SOLIDWORKS", "*." + extFilter.TrimStart('.'), SearchOption.AllDirectories);
                    if (found.Length > 0) return found[0];
                }
                catch { }
            }
            return tpl ?? "";
        }
    }
}
