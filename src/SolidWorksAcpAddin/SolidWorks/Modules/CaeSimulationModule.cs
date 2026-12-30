using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using SolidWorks.Interop.cosworks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swmotionstudy;
using SolidWorksAcpAddin.Acp;

namespace SolidWorksAcpAddin.SolidWorks.Modules
{
    /// <summary>
    /// Encapsulates native SOLIDWORKS CAE domains (excluding third-party add-ins):
    /// 1. SOLIDWORKS Simulation (COSMOSWorks FEA): Static, Frequency/Modal, Buckling, Thermal, Nonlinear, Drop Test, Fatigue, Topology
    ///    - Study lifecycle, FEA Material sync, Fixtures/Restraints, Structural & Thermal Loads, Contacts, Meshing, Solver & Post-Processing (Stress MPa, Displacement mm, FOS, Modal Hz, Thermal °C, Contour Plot PNG).
    /// 2. SOLIDWORKS Motion: Animation, Basic Motion, and Multibody Dynamics Motion Analysis, Time-step calculation, and AVI export.
    /// </summary>
    internal static class CaeSimulationModule
    {
        #region Simulation Add-in Bootstrap & Helpers

        private static ICWStudyManager RequireStudyManager(ISldWorks swApp)
        {
            if (swApp.ActiveDoc == null)
            {
                throw new InvalidOperationException("当前没有打开的零件或装配体文档，无法执行 CAE 仿真操作。");
            }

            ICwAddincallback cb = TryGetSimulationCallback(swApp);
            if (cb == null)
            {
                // Auto-load native SOLIDWORKS Simulation cosworks.dll add-in on demand!
                string exeDir = SwModuleHelpers.Safe(() => swApp.GetExecutablePath(), @"D:\Mechanicals\SolidworksCrop\SOLIDWORKS (2)");
                string[] dllCandidates =
                {
                    Path.Combine(exeDir, @"Simulation\cosworks.dll"),
                    @"D:\Mechanicals\SolidworksCrop\SOLIDWORKS (2)\Simulation\cosworks.dll"
                };

                foreach (string dll in dllCandidates)
                {
                    if (File.Exists(dll))
                    {
                        swApp.LoadAddIn(dll);
                        break;
                    }
                }

                cb = TryGetSimulationCallback(swApp);
            }

            var cwApp = cb?.CosmosWorks;
            if (cwApp == null)
            {
                throw new InvalidOperationException("未能加载 SOLIDWORKS Simulation 原生仿真模块（请确认当前许可证包含 SOLIDWORKS Simulation / Premium）。");
            }

            var cwDoc = cwApp.ActiveDoc as ICWModelDoc;
            var studyMgr = cwDoc?.StudyManager as ICWStudyManager;
            if (studyMgr == null)
            {
                throw new InvalidOperationException("当前活动文档不支持 Simulation StudyManager（请确认活动窗口为零件 .SLDPRT 或装配体 .SLDASM）。");
            }

            return studyMgr;
        }

        private static ICwAddincallback TryGetSimulationCallback(ISldWorks swApp)
        {
            var cb = SwModuleHelpers.Safe(() => swApp.GetAddInObject("SldWorks.Simulation") as ICwAddincallback, null);
            if (cb != null) return cb;
            return SwModuleHelpers.Safe(() => swApp.GetAddInObject("CosmosWorks.CosmosWorks") as ICwAddincallback, null);
        }

        private static ICWStudy GetTargetOrActiveStudy(ICWStudyManager studyMgr, string studyName = null)
        {
            int count = studyMgr.StudyCount;
            if (count <= 0)
            {
                throw new InvalidOperationException("当前模型尚无任何 CAE 算例，请先调用 `cae_study --operation create` 创建算例。");
            }

            if (!string.IsNullOrWhiteSpace(studyName))
            {
                for (int i = 0; i < count; i++)
                {
                    var st = studyMgr.GetStudy(i) as ICWStudy;
                    if (st != null && string.Equals(st.Name, studyName, StringComparison.OrdinalIgnoreCase))
                    {
                        studyMgr.ActiveStudy = i;
                        return st;
                    }
                }
                throw new InvalidOperationException($"未找到名为 `{studyName}` 的 CAE 算例。");
            }

            int activeIdx = studyMgr.ActiveStudy;
            if (activeIdx < 0 || activeIdx >= count) activeIdx = 0;
            var activeStudy = studyMgr.GetStudy(activeIdx) as ICWStudy;
            if (activeStudy == null) throw new InvalidOperationException("无法获取当前活动 CAE 算例。");
            return activeStudy;
        }

        private static object[] CollectTargetEntities(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var list = new List<object>();

            // 1. Explicit persistRefs list if passed
            var persistRefs = JsonHelper.GetList(args, "persistRefs");
            if (persistRefs != null && persistRefs.Count > 0)
            {
                foreach (object pr in persistRefs)
                {
                    string b64 = Convert.ToString(pr ?? "");
                    if (!string.IsNullOrWhiteSpace(b64))
                    {
                        try
                        {
                            if (doc.Extension != null)
                            {
                                byte[] pid = Convert.FromBase64String(b64);
                                object ent = doc.Extension.GetObjectByPersistReference3(pid, out int err);
                                if (ent != null && err == 0) list.Add(ent);
                            }
                        }
                        catch { }
                    }
                }
            }

            string singlePersist = JsonHelper.GetString(args, "persistRef", null);
            if (!string.IsNullOrWhiteSpace(singlePersist))
            {
                try
                {
                    if (doc.Extension != null)
                    {
                        byte[] pid = Convert.FromBase64String(singlePersist);
                        object ent = doc.Extension.GetObjectByPersistReference3(pid, out int err);
                        if (ent != null && err == 0) list.Add(ent);
                    }
                }
                catch { }
            }

            if (list.Count > 0) return list.ToArray();

            // 2. Otherwise collect all currently selected geometric entities in SolidWorks SelectionManager
            var selMgr = doc.SelectionManager as ISelectionMgr;
            int selCount = SwModuleHelpers.Safe(() => selMgr?.GetSelectedObjectCount2(-1) ?? 0, 0);
            for (int i = 1; i <= selCount; i++)
            {
                int idx = i;
                object obj = SwModuleHelpers.Safe(() => selMgr.GetSelectedObject6(idx, -1), null);
                if (obj != null) list.Add(obj);
            }

            return list.ToArray();
        }

        #endregion

        #region 1. CAE Study Lifecycle (`cae_study`)

        public static Dictionary<string, object> ManageStudy(ISldWorks swApp, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            string op = (JsonHelper.GetString(args, "operation", "list") ?? "list").Trim().ToLowerInvariant();
            string name = JsonHelper.GetString(args, "name", "");

            switch (op)
            {
                case "create":
                case "add":
                {
                    string typeKey = (JsonHelper.GetString(args, "studyType", "static") ?? "static").Trim().ToLowerInvariant();
                    int analysisType = ParseStudyType(typeKey);
                    int meshType = ParseMeshType(JsonHelper.GetString(args, "meshType", "solid"));

                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = $"{typeKey.ToUpperInvariant()}_{DateTime.Now:HHmmss}";
                    }

                    int err = 0;
                    var created = studyMgr.CreateNewStudy3(name, analysisType, meshType, out err) as ICWStudy;
                    if (created == null || err != 0)
                    {
                        // Fallback to CreateNewStudy
                        created = studyMgr.CreateNewStudy(name, analysisType, meshType, out err) as ICWStudy;
                    }
                    if (created == null)
                    {
                        throw new InvalidOperationException($"创建 `{typeKey}` CAE 算例失败 (errorCode={err}，请检查许可证是否支持该高级算例类型)。");
                    }
                    break;
                }

                case "activate":
                {
                    GetTargetOrActiveStudy(studyMgr, name);
                    break;
                }

                case "duplicate":
                {
                    string newName = JsonHelper.GetString(args, "newName", name + "_Copy");
                    int err = 0;
                    studyMgr.DuplicateStudy(name, newName, "", 0, out err);
                    if (err != 0) throw new InvalidOperationException($"复制算例 `{name}` 失败 (errorCode={err})。");
                    break;
                }

                case "delete":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("删除算例需提供 name。");
                    studyMgr.DeleteStudy(name);
                    break;
                }
            }

            int total = studyMgr.StudyCount;
            int activeIdx = studyMgr.ActiveStudy;
            var studies = new List<Dictionary<string, object>>();
            for (int i = 0; i < total; i++)
            {
                if (studyMgr.GetStudy(i) is ICWStudy st)
                {
                    var mesh = SwModuleHelpers.Safe(() => st.Mesh as ICWMesh, null);
                    studies.Add(new Dictionary<string, object>
                    {
                        ["index"] = i,
                        ["name"] = st.Name,
                        ["analysisType"] = FormatStudyType(st.AnalysisType),
                        ["meshType"] = FormatMeshType(st.MeshType),
                        ["nodeCount"] = SwModuleHelpers.Safe(() => mesh?.NodeCount ?? 0, 0),
                        ["elementCount"] = SwModuleHelpers.Safe(() => mesh?.ElementCount ?? 0, 0),
                        ["isActive"] = (i == activeIdx)
                    });
                }
            }

            return SwModuleHelpers.Ok("cae_study", $"当前模型共有 {studies.Count} 个 Simulation CAE 算例", new Dictionary<string, object>
            {
                ["studyCount"] = studies.Count,
                ["studies"] = studies
            });
        }

        #endregion

        #region 2. CAE Material Assignment (`cae_material`)

        public static Dictionary<string, object> AssignMaterial(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            var study = GetTargetOrActiveStudy(studyMgr, JsonHelper.GetString(args, "study", null));

            string matName = JsonHelper.GetString(args, "name", null) ?? JsonHelper.GetString(args, "material", null);
            if (string.IsNullOrWhiteSpace(matName) && doc is IPartDoc pd)
            {
                string activeCfg = SwModuleHelpers.Safe(() => doc.ConfigurationManager?.ActiveConfiguration?.Name, "");
                string outDb = "";
                matName = SwModuleHelpers.Safe(() => pd.GetMaterialPropertyName2(activeCfg, out outDb), "");
            }

            if (string.IsNullOrWhiteSpace(matName))
            {
                matName = "普通碳钢";
            }

            string libPath = JsonHelper.GetString(args, "database", null);
            if (string.IsNullOrWhiteSpace(libPath))
            {
                libPath = ResolveMaterialLibraryPath(swApp, matName);
            }

            var solidMgr = study.SolidManager as ICWSolidManager;
            if (solidMgr == null)
            {
                throw new InvalidOperationException("当前算例无实体管理器（SolidManager）。");
            }

            int compCount = solidMgr.ComponentCount;
            int appliedBodies = 0;

            for (int c = 0; c < compCount; c++)
            {
                int cErr = 0;
                if (solidMgr.GetComponentAt(c, out cErr) is ICWSolidComponent comp)
                {
                    int bCount = comp.SolidBodyCount;
                    for (int b = 0; b < bCount; b++)
                    {
                        int bErr = 0;
                        if (comp.GetSolidBodyAt(b, out bErr) is ICWSolidBody body)
                        {
                            if (body.SetLibraryMaterial(libPath, matName) == 0)
                            {
                                appliedBodies++;
                            }
                        }
                    }
                }
            }

            study.UpdateAllComponents();

            return SwModuleHelpers.Ok("cae_material", $"已为算例 `{study.Name}` 中的 {appliedBodies} 个实体赋予材料 `{matName}`", new Dictionary<string, object>
            {
                ["study"] = study.Name,
                ["material"] = matName,
                ["library"] = libPath,
                ["appliedBodyCount"] = appliedBodies
            });
        }

        private static string ResolveMaterialLibraryPath(ISldWorks swApp, string requestedMaterial)
        {
            string exeDir = SwModuleHelpers.Safe(() => swApp.GetExecutablePath(), @"D:\Mechanicals\SolidworksCrop\SOLIDWORKS (2)");
            string[] libs =
            {
                Path.Combine(exeDir, @"lang\chinese-simplified\sldmaterials\solidworks materials.sldmat"),
                Path.Combine(exeDir, @"lang\chinese-simplified\sldmaterials\GB.sldmat"),
                Path.Combine(exeDir, @"lang\english\sldmaterials\solidworks materials.sldmat")
            };

            foreach (string p in libs)
            {
                if (File.Exists(p))
                {
                    try
                    {
                        if (File.ReadAllText(p).IndexOf("\"" + requestedMaterial + "\"", StringComparison.OrdinalIgnoreCase) >= 0)
                            return p;
                    }
                    catch { }
                }
            }
            foreach (string p in libs)
            {
                if (File.Exists(p)) return p;
            }
            return "solidworks materials.sldmat";
        }

        #endregion

        #region 3. CAE Fixtures / Restraints (`cae_restraint`)

        public static Dictionary<string, object> AddRestraint(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            var study = GetTargetOrActiveStudy(studyMgr, JsonHelper.GetString(args, "study", null));
            var lrMgr = study.LoadsAndRestraintsManager as ICWLoadsAndRestraintsManager;
            if (lrMgr == null) throw new InvalidOperationException("无法访问算例载荷与夹具管理器。");

            object[] entities = CollectTargetEntities(doc, args);
            if (entities.Length == 0)
            {
                throw new InvalidOperationException("添加 CAE 夹具约束前，请先在模型上选中需要约束的面/边/顶点（或通过 select_entity / persistRef 指定）。");
            }

            string typeKey = (JsonHelper.GetString(args, "type", "fixed") ?? "fixed").Trim().ToLowerInvariant();
            int err = 0;

            if (typeKey == "prescribed_displacement" || typeKey == "displacement")
            {
                double ux = SwModuleHelpers.GetDouble(args, "uxMm", 0);
                double uy = SwModuleHelpers.GetDouble(args, "uyMm", 0);
                double uz = SwModuleHelpers.GetDouble(args, "uzMm", 0);
                double[] dispVals = { ux, uy, uz, 0, 0, 0 };
                var pd = lrMgr.AddPrescribedDisplacement(dispVals, (int)swsLinearUnit_e.swsLinearUnitMillimeters, entities, null, out err);
                if (pd == null || err != 0) throw new InvalidOperationException($"添加指定位移约束失败 (errorCode={err})。");
                return SwModuleHelpers.Ok("cae_restraint", $"已在 {entities.Length} 个几何实体上添加指定位移约束 [{ux}, {uy}, {uz}] mm", new Dictionary<string, object>
                {
                    ["study"] = study.Name,
                    ["restraintType"] = "prescribed_displacement",
                    ["entityCount"] = entities.Length
                });
            }

            int swsRestraintType;
            switch (typeKey)
            {
                case "immovable": swsRestraintType = (int)swsRestraintType_e.swsRestraintTypeImmovable; break;
                case "roller":
                case "slider": swsRestraintType = (int)swsRestraintType_e.swsRestraintTypeRoller; break;
                case "hinge": swsRestraintType = (int)swsRestraintType_e.swsRestraintTypeHinge; break;
                case "symmetric": swsRestraintType = (int)swsRestraintType_e.swsRestraintTypeSymmetric; break;
                default: swsRestraintType = (int)swsRestraintType_e.swsRestraintTypeFixed; break;
            }

            var restraint = lrMgr.AddRestraint(swsRestraintType, entities, null, out err);
            if (restraint == null || err != 0)
            {
                throw new InvalidOperationException($"添加 `{typeKey}` 夹具约束失败 (errorCode={err})。");
            }

            return SwModuleHelpers.Ok("cae_restraint", $"已在 {entities.Length} 个几何实体上施加 `{typeKey}` 夹具约束", new Dictionary<string, object>
            {
                ["study"] = study.Name,
                ["restraintType"] = typeKey,
                ["entityCount"] = entities.Length
            });
        }

        #endregion

        #region 4. CAE Structural & Thermal Loads (`cae_load`)

        public static Dictionary<string, object> AddLoad(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            var study = GetTargetOrActiveStudy(studyMgr, JsonHelper.GetString(args, "study", null));
            var lrMgr = study.LoadsAndRestraintsManager as ICWLoadsAndRestraintsManager;
            if (lrMgr == null) throw new InvalidOperationException("无法访问算例载荷管理器。");

            string kind = (JsonHelper.GetString(args, "kind", "force") ?? "force").Trim().ToLowerInvariant();
            int err = 0;

            if (kind == "gravity")
            {
                string planeSpec = JsonHelper.GetString(args, "plane", "top");
                SwModuleHelpers.SelectPlaneOrFace(doc, planeSpec, false, 0);
                object[] refArr = CollectTargetEntities(doc, new Dictionary<string, object>());
                object refPlaneObj = refArr.Length > 0 ? refArr[0] : null;
                if (refPlaneObj == null) throw new InvalidOperationException("无法获取重力参考基准面。");

                double gVal = SwModuleHelpers.GetDouble(args, "accelMS2", 9.81);
                bool reverse = JsonHelper.GetBool(args, "reverse", false);
                var grav = lrMgr.AddGravity(refPlaneObj, out err) as ICWGravity;
                if (grav == null || err != 0) throw new InvalidOperationException($"添加重力载荷失败 (errorCode={err})。");

                grav.GravityBeginEdit();
                grav.SetGravitationalAcclerationValues(0, 0, gVal);
                grav.ReverseDirectionNormalToPlane2 = reverse;
                grav.GravityEndEdit();

                return SwModuleHelpers.Ok("cae_load", $"已施加重力加速度 {gVal} m/s²", new Dictionary<string, object>
                {
                    ["study"] = study.Name,
                    ["kind"] = "gravity",
                    ["accelMS2"] = gVal
                });
            }

            object[] entities = CollectTargetEntities(doc, args);
            if (entities.Length == 0)
            {
                throw new InvalidOperationException($"施加 `{kind}` 载荷前，请先在模型上选中承载面/边/顶点（或通过 select_entity / persistRef 指定）。");
            }

            switch (kind)
            {
                case "force":
                case "torque":
                {
                    bool isTorque = kind == "torque";
                    double val = isTorque
                        ? SwModuleHelpers.GetDouble(args, "torqueNm", SwModuleHelpers.GetDouble(args, "value", 10.0))
                        : SwModuleHelpers.GetDouble(args, "forceN", SwModuleHelpers.GetDouble(args, "value", 100.0));
                    bool reverse = JsonHelper.GetBool(args, "reverse", false);

                    int forceType = isTorque
                        ? (int)swsForceType_e.swsForceTypeTorque
                        : (int)swsForceType_e.swsForceTypeNormal;

                    var force = lrMgr.AddForce3(
                        forceType,
                        0, // SelectionType: Faces/Edges/Vertices
                        -1, 0, 0, 0,
                        new double[0], new double[0],
                        false, false, 0, 0,
                        (int)swsUnit_e.swsUnitSI,
                        val,
                        null,
                        reverse,
                        false,
                        entities,
                        null,
                        false,
                        out err) as ICWForce;

                    if (force == null || err != 0)
                    {
                        // Fallback to AddForce
                        force = lrMgr.AddForce(forceType, entities, null, out err) as ICWForce;
                        if (force != null)
                        {
                            force.ForceBeginEdit();
                            force.Unit = (int)swsUnit_e.swsUnitSI;
                            force.NormalForceOrTorqueValue = val;
                            force.ForceEndEdit();
                        }
                    }

                    if (force == null || err != 0)
                    {
                        throw new InvalidOperationException($"施加{(isTorque ? "扭矩" : "力")}载荷失败 (errorCode={err})。");
                    }

                    return SwModuleHelpers.Ok("cae_load", $"已在 {entities.Length} 个几何对象上施加{(isTorque ? $"扭矩 {val} N·m" : $"法向力 {val} N")}", new Dictionary<string, object>
                    {
                        ["study"] = study.Name,
                        ["kind"] = kind,
                        ["value"] = val,
                        ["unit"] = isTorque ? "N*m" : "N"
                    });
                }

                case "pressure":
                {
                    double mpa = SwModuleHelpers.GetDouble(args, "pressureMpa", SwModuleHelpers.GetDouble(args, "value", 1.0));
                    bool reverse = JsonHelper.GetBool(args, "reverse", false);
                    var press = lrMgr.AddPressure(0, entities, null, out err) as ICWPressure;
                    if (press == null || err != 0) throw new InvalidOperationException($"施加压强载荷失败 (errorCode={err})。");

                    press.PressureBeginEdit();
                    press.Unit = (int)swsPressureUnit_e.swsPressureUnit_NewtonsPerMillimeterSquared; // 1 N/mm^2 == 1 MPa
                    press.Value = mpa;
                    press.ReverseDirection = reverse ? 1 : 0;
                    press.PressureEndEdit();

                    return SwModuleHelpers.Ok("cae_load", $"已在 {entities.Length} 个面上施加均布压强 {mpa} MPa", new Dictionary<string, object>
                    {
                        ["study"] = study.Name,
                        ["kind"] = "pressure",
                        ["pressureMpa"] = mpa
                    });
                }

                case "temperature":
                {
                    double tempC = SwModuleHelpers.GetDouble(args, "temperatureC", SwModuleHelpers.GetDouble(args, "value", 85.0));
                    var temp = lrMgr.AddTemperature(entities, out err) as ICWTemperature;
                    if (temp == null || err != 0) throw new InvalidOperationException($"施加温度边界失败 (errorCode={err}，请确认当前算例为热力算例 Thermal)。");

                    temp.TemperatureBeginEdit();
                    temp.Unit = (int)swsTemperatureUnit_e.swsTemperatureUnitCelsius;
                    temp.TemperatureValue = tempC;
                    temp.TemperatureEndEdit();

                    return SwModuleHelpers.Ok("cae_load", $"已施加恒温边界 {tempC} °C", new Dictionary<string, object>
                    {
                        ["study"] = study.Name,
                        ["kind"] = "temperature",
                        ["temperatureC"] = tempC
                    });
                }

                case "convection":
                {
                    double h = SwModuleHelpers.GetDouble(args, "coeffWM2K", 15.0);
                    double ambC = SwModuleHelpers.GetDouble(args, "ambientTempC", 25.0);
                    double ambK = ambC + 273.15;

                    var conv = lrMgr.AddConvection(entities, out err) as ICWConvection;
                    if (conv == null || err != 0) throw new InvalidOperationException($"施加对流换热边界失败 (errorCode={err})。");

                    conv.ConvectionBeginEdit();
                    conv.Unit = (int)swsUnit_e.swsUnitSI; // SI uses W/(m^2*K) and Kelvin
                    conv.ConvectionCoefficient = h;
                    conv.BulkAmbientTemperature = ambK;
                    conv.ConvectionEndEdit();

                    return SwModuleHelpers.Ok("cae_load", $"已施加对流边界 h={h} W/(m²·K), 环境温度={ambC} °C", new Dictionary<string, object>
                    {
                        ["study"] = study.Name,
                        ["kind"] = "convection",
                        ["coeffWM2K"] = h,
                        ["ambientTempC"] = ambC
                    });
                }

                case "heat_power":
                {
                    double watts = SwModuleHelpers.GetDouble(args, "powerW", SwModuleHelpers.GetDouble(args, "value", 5.0));
                    var hp = lrMgr.AddHeatPower(entities, out err) as ICWHeatPower;
                    if (hp == null || err != 0) throw new InvalidOperationException($"施加热功率载荷失败 (errorCode={err})。");

                    hp.HeatPowerBeginEdit();
                    hp.Unit = (int)swsUnit_e.swsUnitSI; // Watts
                    hp.HPValue = watts;
                    hp.HeatPowerEndEdit();

                    return SwModuleHelpers.Ok("cae_load", $"已施加发热功率 {watts} W", new Dictionary<string, object>
                    {
                        ["study"] = study.Name,
                        ["kind"] = "heat_power",
                        ["powerW"] = watts
                    });
                }

                default:
                    throw new InvalidOperationException($"不支持的载荷类型 `{kind}`（支持 force, torque, pressure, gravity, temperature, convection, heat_power）。");
            }
        }

        #endregion

        #region 5. CAE Component Contacts, Meshing & Solving (`cae_contact`, `cae_mesh`, `cae_solve`, `cae_results`)

        public static Dictionary<string, object> ConfigureContact(ISldWorks swApp, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            var study = GetTargetOrActiveStudy(studyMgr, JsonHelper.GetString(args, "study", null));
            var contactMgr = study.ContactManager as ICWContactManager;
            if (contactMgr == null) throw new InvalidOperationException("无法访问算例接触管理器。");

            string typeKey = (JsonHelper.GetString(args, "type", "bonded") ?? "bonded").Trim().ToLowerInvariant();
            int swContactType;
            switch (typeKey)
            {
                case "no_penetration": swContactType = (int)swsContactType_e.swsContactTypeStaticNoPenetration; break;
                case "allow_penetration": swContactType = (int)swsContactType_e.swsContactTypeAllowPenetration; break;
                case "free":
                case "insulated": swContactType = (int)swsContactType_e.swsContactTypeFreeOrInsulated; break;
                default: swContactType = (int)swsContactType_e.swsContactTypeBonded; break;
            }

            contactMgr.SetGlobalContact(swContactType, 0);
            return SwModuleHelpers.Ok("cae_contact", $"已将算例 `{study.Name}` 全局接触设为 `{typeKey}`", new Dictionary<string, object>
            {
                ["study"] = study.Name,
                ["globalContact"] = typeKey
            });
        }

        public static Dictionary<string, object> CreateMesh(ISldWorks swApp, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            var study = GetTargetOrActiveStudy(studyMgr, JsonHelper.GetString(args, "study", null));
            var mesh = study.Mesh as ICWMesh;

            if (mesh != null)
            {
                string quality = (JsonHelper.GetString(args, "quality", "high") ?? "high").Trim().ToLowerInvariant();
                mesh.Quality = quality == "draft" ? 0 : 1;
                if (JsonHelper.GetBool(args, "curvatureBased", true))
                {
                    mesh.MesherType = 1; // Curvature-based mesher handles complex fillets/PCB assemblies reliably
                }
            }

            double elemSizeMm = SwModuleHelpers.GetDouble(args, "elementSizeMm", 0.0);
            double tolMm = SwModuleHelpers.GetDouble(args, "toleranceMm", elemSizeMm > 0 ? elemSizeMm * 0.05 : 0.0);

            // Passing 0, 0 lets SOLIDWORKS Simulation compute optimal default element size & tolerance automatically
            int err = study.CreateMesh((int)swsLinearUnit_e.swsLinearUnitMillimeters, elemSizeMm, tolMm);
            if (err != 0)
            {
                throw new InvalidOperationException($"CAE 有限元网格划分失败 (errorCode={err}，请检查是否存在零厚度几何干涉或尝试调小 elementSizeMm)。");
            }

            mesh = study.Mesh as ICWMesh;
            int nodes = SwModuleHelpers.Safe(() => mesh?.NodeCount ?? 0, 0);
            int elems = SwModuleHelpers.Safe(() => mesh?.ElementCount ?? 0, 0);
            double aspect = SwModuleHelpers.Safe(() => mesh != null ? Math.Round(mesh.MaxAspectRatio, 3) : 0.0, 0.0);

            return SwModuleHelpers.Ok("cae_mesh", $"网格划分成功：节点数 {nodes}，单元数 {elems}，最大纵横比 {aspect}", new Dictionary<string, object>
            {
                ["study"] = study.Name,
                ["nodeCount"] = nodes,
                ["elementCount"] = elems,
                ["maxAspectRatio"] = aspect
            });
        }

        public static Dictionary<string, object> RunSolve(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            var study = GetTargetOrActiveStudy(studyMgr, JsonHelper.GetString(args, "study", null));

            var mesh = study.Mesh as ICWMesh;
            if (JsonHelper.GetBool(args, "autoMesh", true) && (mesh == null || mesh.ElementCount <= 0))
            {
                CreateMesh(swApp, args);
            }

            int solveErr = study.RunAnalysis();
            if (solveErr != 0)
            {
                throw new InvalidOperationException($"CAE 求解器运行失败 (errorCode={solveErr}，请确认已为全部实体指定材料、已添加足够的夹具约束防止刚体位移、且已施加有效载荷)。");
            }

            var summary = ExtractResultsInternal(doc, study, args);
            return SwModuleHelpers.Ok("cae_solve", $"算例 `{study.Name}` 求解完成！", summary);
        }

        public static Dictionary<string, object> GetResults(ISldWorks swApp, IModelDoc2 doc, Dictionary<string, object> args)
        {
            var studyMgr = RequireStudyManager(swApp);
            var study = GetTargetOrActiveStudy(studyMgr, JsonHelper.GetString(args, "study", null));
            var summary = ExtractResultsInternal(doc, study, args);
            return SwModuleHelpers.Ok("cae_results", $"已读取算例 `{study.Name}` 后处理校核结果", summary);
        }

        private static Dictionary<string, object> ExtractResultsInternal(IModelDoc2 doc, ICWStudy study, Dictionary<string, object> args)
        {
            var results = study.Results as ICWResults;
            if (results == null)
            {
                throw new InvalidOperationException($"算例 `{study.Name}` 尚无可用求解结果（请先执行 cae_solve）。");
            }

            int step = Math.Max(1, JsonHelper.GetInt(args, "step", 1));
            var data = new Dictionary<string, object>
            {
                ["study"] = study.Name,
                ["analysisType"] = FormatStudyType(study.AnalysisType)
            };

            int studyType = study.AnalysisType;

            // 1. Structural Stress (Von Mises in MPa), Displacement (URES in mm), and Factor of Safety (FOS)
            if (studyType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic ||
                studyType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear ||
                studyType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDropTest ||
                studyType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic)
            {
                int err = 0;
                // GetMinMaxStress returns [minNode, minVal, maxNode, maxVal]
                object rawStress = results.GetMinMaxStress(
                    (int)swsStressComponent_e.swsStressComponentVON,
                    0, step, null,
                    (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, // MPa
                    out err);
                if (err == 0 && rawStress is object[] sArr && sArr.Length >= 4)
                {
                    data["vonMisesStressMpa"] = new Dictionary<string, object>
                    {
                        ["minNode"] = Convert.ToInt32(sArr[0]),
                        ["minMpa"] = Math.Round(Convert.ToDouble(sArr[1]), 4),
                        ["maxNode"] = Convert.ToInt32(sArr[2]),
                        ["maxMpa"] = Math.Round(Convert.ToDouble(sArr[3]), 4)
                    };
                }

                int dErr = 0;
                object rawDisp = results.GetMinMaxDisplacement(
                    (int)swsDisplacementComponent_e.swsDisplacementComponentURES,
                    step, null,
                    (int)swsLinearUnit_e.swsLinearUnitMillimeters,
                    out dErr);
                if (dErr == 0 && rawDisp is object[] dArr && dArr.Length >= 4)
                {
                    data["resultantDisplacementMm"] = new Dictionary<string, object>
                    {
                        ["minNode"] = Convert.ToInt32(dArr[0]),
                        ["minMm"] = Math.Round(Convert.ToDouble(dArr[1]), 6),
                        ["maxNode"] = Convert.ToInt32(dArr[2]),
                        ["maxMm"] = Math.Round(Convert.ToDouble(dArr[3]), 6)
                    };
                }

                int fosErr = 0;
                object rawFos = SwModuleHelpers.Safe(() => results.GetMinMaxFactorOfSafety(true, null, (int)swsStressComponent_e.swsStressComponentVON, 0, out fosErr), null);
                if (fosErr == 0 && rawFos is double[] fosArr && fosArr.Length >= 2)
                {
                    data["minFactorOfSafety"] = Math.Round(fosArr[0], 4);
                    data["maxFactorOfSafety"] = Math.Round(fosArr[1], 4);
                }
                else if (fosErr == 0 && rawFos is object[] fosObj && fosObj.Length >= 2)
                {
                    data["minFactorOfSafety"] = Math.Round(Convert.ToDouble(fosObj[0]), 4);
                }
            }

            // 2. Frequency / Modal Study -> Resonant Natural Frequencies (Hz)
            if (studyType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFrequency)
            {
                int fErr = 0;
                object rawFreqs = results.GetResonantFrequencies(out fErr);
                if (fErr == 0 && rawFreqs is double[] hzArr)
                {
                    var rounded = new List<double>();
                    foreach (double hz in hzArr) rounded.Add(Math.Round(hz, 3));
                    data["resonantFrequenciesHz"] = rounded;
                }
            }

            // 3. Buckling Study -> Critical Buckling Load Factors
            if (studyType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeBuckling)
            {
                int bErr = 0;
                object rawBlf = results.GetBucklingLoadFactors(out bErr);
                if (bErr == 0 && rawBlf is double[] blfArr)
                {
                    var rounded = new List<double>();
                    foreach (double f in blfArr) rounded.Add(Math.Round(f, 4));
                    data["bucklingLoadFactors"] = rounded;
                }
            }

            // 4. Thermal Study -> Min/Max Temperature (°C)
            if (studyType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeThermal)
            {
                int tErr = 0;
                object rawTherm = results.GetMinMaxThermal(0, step, null, (int)swsTemperatureUnit_e.swsTemperatureUnitCelsius, out tErr);
                if (tErr == 0 && rawTherm is object[] tArr && tArr.Length >= 4)
                {
                    data["temperatureCelsius"] = new Dictionary<string, object>
                    {
                        ["minNode"] = Convert.ToInt32(tArr[0]),
                        ["minC"] = Math.Round(Convert.ToDouble(tArr[1]), 3),
                        ["maxNode"] = Convert.ToInt32(tArr[2]),
                        ["maxC"] = Math.Round(Convert.ToDouble(tArr[3]), 3)
                    };
                }
            }

            // Available plots & optional plot activation + contour PNG export
            var plotNames = new List<string>();
            if (SwModuleHelpers.Safe(() => results.GetPlotNames() as object[], null) is object[] pObjs)
            {
                foreach (object po in pObjs) if (po != null) plotNames.Add(Convert.ToString(po));
            }
            else if (SwModuleHelpers.Safe(() => results.GetPlotNames() as string[], null) is string[] pStrs)
            {
                plotNames.AddRange(pStrs);
            }
            data["plots"] = plotNames;

            string activatePlot = JsonHelper.GetString(args, "activatePlot", null);
            if (!string.IsNullOrWhiteSpace(activatePlot))
            {
                results.ActivatePlot(activatePlot);
                data["activatedPlot"] = activatePlot;
            }
            else if (plotNames.Count > 0 && !string.IsNullOrWhiteSpace(JsonHelper.GetString(args, "screenshotPath", null)))
            {
                results.ActivatePlot(plotNames[0]);
            }

            string screenshotPath = JsonHelper.GetString(args, "screenshotPath", null);
            if (!string.IsNullOrWhiteSpace(screenshotPath))
            {
                string fullPng = Path.GetFullPath(screenshotPath);
                string dir = Path.GetDirectoryName(fullPng);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                doc.ViewZoomtofit2();
                string tmpBmp = Path.Combine(Path.GetTempPath(), "sw_cae_plot_" + Guid.NewGuid().ToString("N") + ".bmp");
                try
                {
                    if (doc.SaveBMP(tmpBmp, 0, 0) && File.Exists(tmpBmp))
                    {
                        using (var bmp = new Bitmap(tmpBmp)) bmp.Save(fullPng, ImageFormat.Png);
                        data["screenshotPath"] = fullPng;
                    }
                }
                finally
                {
                    try { if (File.Exists(tmpBmp)) File.Delete(tmpBmp); } catch { }
                }
            }

            return data;
        }

        private static int ParseStudyType(string key)
        {
            switch (key)
            {
                case "frequency":
                case "modal": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFrequency;
                case "buckling": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeBuckling;
                case "thermal": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeThermal;
                case "nonlinear": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear;
                case "drop_test":
                case "droptest": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDropTest;
                case "fatigue": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue;
                case "dynamic": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic;
                case "topology": return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static;
                default: return (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic;
            }
        }

        private static string FormatStudyType(int t)
        {
            switch ((swsAnalysisStudyType_e)t)
            {
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic: return "Static";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeFrequency: return "Frequency";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeBuckling: return "Buckling";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeThermal: return "Thermal";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear: return "Nonlinear";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeDropTest: return "DropTest";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue: return "Fatigue";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic: return "Dynamic";
                case swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static: return "Topology";
                default: return $"Type({t})";
            }
        }

        private static int ParseMeshType(string key)
        {
            switch ((key ?? "solid").Trim().ToLowerInvariant())
            {
                case "shell":
                case "surface": return (int)swsMeshType_e.swsMeshTypeSurfaces;
                case "mid_surface": return (int)swsMeshType_e.swsMeshTypeMidSurface;
                case "mixed": return (int)swsMeshType_e.swsMeshTypeMixed;
                case "beam": return (int)swsMeshType_e.swsMeshTypeBeam;
                default: return (int)swsMeshType_e.swsMeshTypeSolid;
            }
        }

        private static string FormatMeshType(int m)
        {
            switch ((swsMeshType_e)m)
            {
                case swsMeshType_e.swsMeshTypeSolid: return "Solid";
                case swsMeshType_e.swsMeshTypeSurfaces: return "Shell";
                case swsMeshType_e.swsMeshTypeMidSurface: return "MidSurface";
                case swsMeshType_e.swsMeshTypeMixed: return "Mixed";
                case swsMeshType_e.swsMeshTypeBeam: return "Beam";
                default: return $"Mesh({m})";
            }
        }

        #endregion

        #region 6. SOLIDWORKS Motion Kinematics & Multibody Dynamics (`cae_motion`)

        public static Dictionary<string, object> MotionStudy(IModelDoc2 doc, Dictionary<string, object> args)
        {
            var motionMgr = doc.Extension?.GetMotionStudyManager() as IMotionStudyManager;
            if (motionMgr == null)
            {
                throw new InvalidOperationException("当前文档无法获取 MotionStudyManager（请确认活动窗口为装配体或零件文档）。");
            }

            string op = (JsonHelper.GetString(args, "operation", "list") ?? "list").Trim().ToLowerInvariant();
            string name = JsonHelper.GetString(args, "name", "");

            IMotionStudy ResolveMotionStudy()
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var s = motionMgr.GetMotionStudy(name);
                    if (s != null) return s;
                }
                if (motionMgr.GetMotionStudyNames() is string[] existing && existing.Length > 0)
                {
                    return motionMgr.GetMotionStudy(existing[0]);
                }
                return motionMgr.CreateMotionStudy();
            }

            switch (op)
            {
                case "create":
                {
                    var created = motionMgr.CreateMotionStudy();
                    if (created == null) throw new InvalidOperationException("创建运动算例失败。");
                    if (!string.IsNullOrWhiteSpace(name)) created.Name = name;
                    ApplyMotionStudyType(created, JsonHelper.GetString(args, "studyType", null));
                    created.Activate();
                    break;
                }

                case "activate":
                {
                    var target = ResolveMotionStudy();
                    if (target == null) throw new InvalidOperationException($"未找到运动算例 `{name}`。");
                    target.Activate();
                    ApplyMotionStudyType(target, JsonHelper.GetString(args, "studyType", null));
                    break;
                }

                case "rotate_animation":
                {
                    var target = ResolveMotionStudy();
                    target.Activate();
                    int axis = JsonHelper.GetInt(args, "axis", 1); // 0=X, 1=Y, 2=Z
                    int rotations = Math.Max(1, JsonHelper.GetInt(args, "rotations", 1));
                    double duration = SwModuleHelpers.GetDouble(args, "durationSec", 5.0);
                    target.CreateByRotateModel(true, axis, rotations, 0, duration, 0);
                    break;
                }

                case "explode_animation":
                case "collapse_animation":
                {
                    var target = ResolveMotionStudy();
                    target.Activate();
                    double duration = SwModuleHelpers.GetDouble(args, "durationSec", 4.0);
                    if (op == "explode_animation") target.CreateByExplode(false, duration, 0);
                    else target.CreateByCollapse(false, duration, SwModuleHelpers.GetDouble(args, "startTimeSec", 0));
                    break;
                }

                case "calculate":
                case "solve":
                {
                    var target = ResolveMotionStudy();
                    target.Activate();
                    ApplyMotionStudyType(target, JsonHelper.GetString(args, "studyType", null));
                    double endTime = SwModuleHelpers.GetDouble(args, "durationSec", 0);
                    if (endTime > 0) target.SetTime(endTime);
                    if (!target.Calculate())
                    {
                        throw new InvalidOperationException($"运动算例 `{target.Name}` 求解计算失败。");
                    }
                    return SwModuleHelpers.Ok("cae_motion", $"运动算例 `{target.Name}` 求解完成", new Dictionary<string, object>
                    {
                        ["motionStudy"] = target.Name,
                        ["studyType"] = FormatMotionType(target.StudyType),
                        ["timeSec"] = target.GetTime()
                    });
                }

                case "export_avi":
                {
                    var target = ResolveMotionStudy();
                    target.Activate();
                    string outAvi = JsonHelper.GetString(args, "outputPath", null);
                    if (string.IsNullOrWhiteSpace(outAvi))
                    {
                        string dir = string.IsNullOrWhiteSpace(doc.GetPathName())
                            ? System.Environment.GetFolderPath(System.Environment.SpecialFolder.DesktopDirectory)
                            : Path.GetDirectoryName(doc.GetPathName());
                        outAvi = Path.Combine(dir, Path.GetFileNameWithoutExtension(doc.GetTitle()) + "_Motion.avi");
                    }
                    string parent = Path.GetDirectoryName(outAvi);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                    var aviParam = motionMgr.CreateAVIParameter();
                    bool saved = target.SaveToAVI(Path.GetFullPath(outAvi), aviParam);
                    if (!saved) throw new InvalidOperationException($"导出运动算例 AVI 视频失败: {outAvi}");
                    return SwModuleHelpers.Ok("cae_motion", $"运动算例视频已导出: {outAvi}", new Dictionary<string, object>
                    {
                        ["outputPath"] = Path.GetFullPath(outAvi)
                    });
                }

                case "delete":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("删除运动算例需提供 name。");
                    motionMgr.DeleteMotionStudy(name);
                    break;
                }
            }

            var list = new List<Dictionary<string, object>>();
            if (motionMgr.GetMotionStudyNames() is string[] names)
            {
                foreach (string mn in names)
                {
                    var ms = motionMgr.GetMotionStudy(mn);
                    if (ms != null)
                    {
                        list.Add(new Dictionary<string, object>
                        {
                            ["name"] = ms.Name,
                            ["studyType"] = FormatMotionType(ms.StudyType),
                            ["isActive"] = ms.IsActive,
                            ["featureCount"] = SwModuleHelpers.Safe(() => ms.GetMotionFeaturesCount(), 0)
                        });
                    }
                }
            }

            return SwModuleHelpers.Ok("cae_motion", $"当前文档共有 {list.Count} 个运动仿真算例", new Dictionary<string, object>
            {
                ["count"] = list.Count,
                ["motionStudies"] = list
            });
        }

        private static void ApplyMotionStudyType(IMotionStudy study, string typeStr)
        {
            if (string.IsNullOrWhiteSpace(typeStr)) return;
            switch (typeStr.Trim().ToLowerInvariant())
            {
                case "animation":
                    study.StudyType = (int)swMotionStudyType_e.swMotionStudyTypeAssembly;
                    break;
                case "basic_motion":
                    study.StudyType = (int)swMotionStudyType_e.swMotionStudyTypePhysicalSimulation;
                    break;
                case "motion_analysis":
                case "dynamics":
                    study.StudyType = (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion;
                    break;
            }
        }

        private static string FormatMotionType(int t)
        {
            switch ((swMotionStudyType_e)t)
            {
                case swMotionStudyType_e.swMotionStudyTypeAssembly: return "Animation";
                case swMotionStudyType_e.swMotionStudyTypePhysicalSimulation: return "BasicMotion";
                case swMotionStudyType_e.swMotionStudyTypeCosmosMotion:
                case swMotionStudyType_e.swMotionStudyTypeNewCosmosMotion: return "MotionAnalysis";
                default: return $"MotionType({t})";
            }
        }

        #endregion
    }
}
