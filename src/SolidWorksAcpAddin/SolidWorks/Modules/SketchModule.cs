using System;
using System.Collections.Generic;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates all native SolidWorks 2D/3D Sketch operations:
    /// declarative batch profile drawing (lines, centerlines, rectangles, circles, arcs, polygons, slots, points, text, fillets, chamfers),
    /// geometric constraint relations, convert-entities, and offset-entities.
    /// </summary>
    internal static class SketchModule
    {
        public static Dictionary<string, object> SketchCreate(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var skMgr = doc.SketchManager;
            if (skMgr == null) throw new InvalidOperationException("无法访问当前文档的 SketchManager。");

            bool is3D = JsonHelper.GetBool(args, "is3D", false);
            string planeSpec = JsonHelper.GetString(args, "plane", "front");
            bool editExisting = !string.IsNullOrWhiteSpace(JsonHelper.GetString(args, "sketchName", null));

            if (editExisting)
            {
                string skName = JsonHelper.GetString(args, "sketchName", "");
                var existing = SwModuleHelpers.FindFeature(doc, skName);
                if (existing == null) throw new InvalidOperationException($"未找到要编辑的草图 `{skName}`。");
                doc.ClearSelection2(true);
                existing.Select2(false, 0);
                doc.EditSketch();
            }
            else if (is3D)
            {
                if (skMgr.ActiveSketch == null) skMgr.Insert3DSketch(true);
            }
            else
            {
                if (skMgr.ActiveSketch == null)
                {
                    if (!SwModuleHelpers.SelectPlaneOrFace(doc, planeSpec, false, 0))
                    {
                        throw new InvalidOperationException($"无法选中草图基准面或平面 `{planeSpec}`。");
                    }
                    skMgr.InsertSketch(true);
                }
            }

            var entities = JsonHelper.GetList(args, "entities");
            int createdCount = 0;

            bool prevAddToDb = skMgr.AddToDB;
            skMgr.AddToDB = true; // Bypass cursor auto-inference snapping for exact millimeter coordinates
            try
            {
                if (entities != null)
                {
                    foreach (object raw in entities)
                    {
                        if (raw is IDictionary<string, object> ent)
                        {
                            DrawSingleEntity(doc, skMgr, ent);
                            createdCount++;
                        }
                    }
                }
            }
            finally
            {
                skMgr.AddToDB = prevAddToDb;
            }

            bool keepOpen = JsonHelper.GetBool(args, "keepOpen", false);
            if (!keepOpen && skMgr.ActiveSketch != null)
            {
                if (is3D) skMgr.Insert3DSketch(true);
                else skMgr.InsertSketch(true);
            }

            var latestSketch = SwModuleHelpers.FindLatestSketchFeature(doc);
            string createdSketchName = latestSketch != null ? latestSketch.Name : "";

            string customName = JsonHelper.GetString(args, "name", null);
            if (!string.IsNullOrWhiteSpace(customName) && latestSketch != null && !editExisting)
            {
                try { latestSketch.Name = customName; createdSketchName = customName; } catch { }
            }

            doc.GraphicsRedraw2();
            return SwModuleHelpers.Ok("sketch_create", $"草图 `{createdSketchName}` 绘制完成（共创建 {createdCount} 个图元）", new Dictionary<string, object>
            {
                ["sketchName"] = createdSketchName,
                ["entityCount"] = createdCount,
                ["isOpen"] = keepOpen
            });
        }

        private static void DrawSingleEntity(IModelDoc2 doc, ISketchManager skMgr, IDictionary<string, object> ent)
        {
            string type = (JsonHelper.GetString(ent, "type", "line") ?? "line").Trim().ToLowerInvariant().Replace('-', '_');
            bool construction = JsonHelper.GetBool(ent, "construction", false) || JsonHelper.GetBool(ent, "forConstruction", false);

            switch (type)
            {
                case "line":
                {
                    double x1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x1"));
                    double y1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y1"));
                    double z1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "z1"));
                    double x2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x2"));
                    double y2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y2"));
                    double z2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "z2"));
                    var seg = construction
                        ? skMgr.CreateCenterLine(x1, y1, z1, x2, y2, z2)
                        : skMgr.CreateLine(x1, y1, z1, x2, y2, z2);
                    if (seg != null && construction) seg.ConstructionGeometry = true;
                    break;
                }

                case "centerline":
                {
                    double x1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x1"));
                    double y1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y1"));
                    double z1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "z1"));
                    double x2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x2"));
                    double y2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y2"));
                    double z2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "z2"));
                    skMgr.CreateCenterLine(x1, y1, z1, x2, y2, z2);
                    break;
                }

                case "rectangle":
                case "corner_rectangle":
                {
                    double x1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x1"));
                    double y1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y1"));
                    double x2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x2"));
                    double y2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y2"));
                    skMgr.CreateCornerRectangle(x1, y1, 0, x2, y2, 0);
                    break;
                }

                case "center_rectangle":
                {
                    double cx = SwModuleHelpers.GetDouble(ent, "cx", SwModuleHelpers.GetDouble(ent, "x", 0));
                    double cy = SwModuleHelpers.GetDouble(ent, "cy", SwModuleHelpers.GetDouble(ent, "y", 0));
                    double w = SwModuleHelpers.GetDouble(ent, "width", SwModuleHelpers.GetDouble(ent, "w", 20));
                    double h = SwModuleHelpers.GetDouble(ent, "height", SwModuleHelpers.GetDouble(ent, "h", 20));
                    skMgr.CreateCenterRectangle(
                        SwModuleHelpers.MmToM(cx),
                        SwModuleHelpers.MmToM(cy),
                        0,
                        SwModuleHelpers.MmToM(cx + w / 2.0),
                        SwModuleHelpers.MmToM(cy + h / 2.0),
                        0);
                    break;
                }

                case "circle":
                {
                    double cx = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "cx", SwModuleHelpers.GetDouble(ent, "x", 0)));
                    double cy = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "cy", SwModuleHelpers.GetDouble(ent, "y", 0)));
                    double rMm = ent.ContainsKey("diameter")
                        ? SwModuleHelpers.GetDouble(ent, "diameter") / 2.0
                        : SwModuleHelpers.GetDouble(ent, "radius", 5.0);
                    var seg = skMgr.CreateCircleByRadius(cx, cy, 0, SwModuleHelpers.MmToM(rMm));
                    if (seg != null && construction) seg.ConstructionGeometry = true;
                    break;
                }

                case "arc":
                case "arc_center":
                {
                    double cx = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "cx"));
                    double cy = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "cy"));
                    double sx = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "sx", SwModuleHelpers.GetDouble(ent, "x1")));
                    double sy = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "sy", SwModuleHelpers.GetDouble(ent, "y1")));
                    double ex = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "ex", SwModuleHelpers.GetDouble(ent, "x2")));
                    double ey = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "ey", SwModuleHelpers.GetDouble(ent, "y2")));
                    short dir = (short)JsonHelper.GetInt(ent, "direction", 1);
                    skMgr.CreateArc(cx, cy, 0, sx, sy, 0, ex, ey, 0, dir);
                    break;
                }

                case "polygon":
                {
                    double cx = SwModuleHelpers.GetDouble(ent, "cx", 0);
                    double cy = SwModuleHelpers.GetDouble(ent, "cy", 0);
                    double rMm = ent.ContainsKey("diameter")
                        ? SwModuleHelpers.GetDouble(ent, "diameter") / 2.0
                        : SwModuleHelpers.GetDouble(ent, "radius", 10.0);
                    int sides = Math.Max(3, JsonHelper.GetInt(ent, "sides", 6));
                    bool inscribed = JsonHelper.GetBool(ent, "inscribed", true);
                    skMgr.CreatePolygon(
                        SwModuleHelpers.MmToM(cx),
                        SwModuleHelpers.MmToM(cy),
                        0,
                        SwModuleHelpers.MmToM(cx + rMm),
                        SwModuleHelpers.MmToM(cy),
                        0,
                        sides,
                        inscribed);
                    break;
                }

                case "slot":
                {
                    double x1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x1", -10));
                    double y1 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y1", 0));
                    double x2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x2", 10));
                    double y2 = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y2", 0));
                    double widthM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "width", 6));
                    skMgr.CreateSketchSlot(
                        (int)swSketchSlotCreationType_e.swSketchSlotCreationType_line,
                        (int)swSketchSlotLengthType_e.swSketchSlotLengthType_CenterCenter,
                        widthM,
                        x1, y1, 0, x2, y2, 0, 0, 0, 0, 1, false);
                    break;
                }

                case "point":
                {
                    double x = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x"));
                    double y = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y"));
                    double z = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "z"));
                    skMgr.CreatePoint(x, y, z);
                    break;
                }

                case "text":
                {
                    double x = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "x"));
                    double y = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(ent, "y"));
                    string txt = JsonHelper.GetString(ent, "text", "SOLIDWORKS");
                    doc.InsertSketchText(x, y, 0, txt, 0, 0, 0, 100, 100);
                    break;
                }

                default:
                    throw new InvalidOperationException($"不支持的草图图元类型 `{type}`（支持 line, centerline, rectangle, center_rectangle, circle, arc, polygon, slot, point, text）。");
            }
        }

        public static Dictionary<string, object> SketchRelation(IModelDoc2 doc, Dictionary<string, object> args)
        {
            string rel = (JsonHelper.GetString(args, "relation", "") ?? "").Trim().ToLowerInvariant();
            string swConstraintId;
            switch (rel)
            {
                case "horizontal": swConstraintId = "sgHORIZONTAL2D"; break;
                case "vertical": swConstraintId = "sgVERTICAL2D"; break;
                case "collinear": swConstraintId = "sgCOLLINEAR"; break;
                case "coradial": swConstraintId = "sgCORADIAL"; break;
                case "perpendicular": swConstraintId = "sgPERPENDICULAR"; break;
                case "parallel": swConstraintId = "sgPARALLEL"; break;
                case "tangent": swConstraintId = "sgTANGENT"; break;
                case "concentric": swConstraintId = "sgCONCENTRIC"; break;
                case "midpoint": swConstraintId = "sgATMIDDLE"; break;
                case "coincident": swConstraintId = "sgCOINCIDENT"; break;
                case "equal": swConstraintId = "sgSAMELENGTH"; break;
                case "symmetric": swConstraintId = "sgSYMMETRIC"; break;
                case "fix":
                case "fixed": swConstraintId = "sgFIXED"; break;
                default:
                    swConstraintId = rel.StartsWith("sg", StringComparison.OrdinalIgnoreCase) ? rel : "sg" + rel.ToUpperInvariant();
                    break;
            }

            doc.SketchAddConstraints(swConstraintId);
            return SwModuleHelpers.Ok("sketch_relation", $"已对选中草图实体添加几何关系 `{swConstraintId}`", new Dictionary<string, object>
            {
                ["constraint"] = swConstraintId
            });
        }

        public static Dictionary<string, object> SketchConvertOrOffset(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var skMgr = doc.SketchManager;
            if (skMgr == null) throw new InvalidOperationException("无法访问 SketchManager。");

            string mode = (JsonHelper.GetString(args, "mode", "convert") ?? "convert").Trim().ToLowerInvariant();
            bool chain = JsonHelper.GetBool(args, "chain", true);
            bool closeAfter = JsonHelper.GetBool(args, "closeSketch", false);

            bool ok;
            if (mode == "offset")
            {
                double offsetM = SwModuleHelpers.MmToM(SwModuleHelpers.GetDouble(args, "offsetMm", 2.0));
                bool both = JsonHelper.GetBool(args, "bothDirections", false);
                bool capEnds = JsonHelper.GetBool(args, "capEnds", false);
                ok = skMgr.SketchOffset2(offsetM, both, chain, capEnds ? 1 : 0, 0, true);
            }
            else
            {
                bool innerLoops = JsonHelper.GetBool(args, "innerLoops", false);
                ok = skMgr.SketchUseEdge3(chain, innerLoops);
            }

            if (closeAfter && skMgr.ActiveSketch != null)
            {
                skMgr.InsertSketch(true);
            }

            if (!ok)
            {
                throw new InvalidOperationException($"执行草图 `{mode}` 失败（请确认已处于活动草图并选中目标边/面）。");
            }

            return SwModuleHelpers.Ok("sketch_convert_offset", $"草图 `{mode}` 执行成功", new Dictionary<string, object>
            {
                ["mode"] = mode
            });
        }
    }
}
