using System;
using System.Collections.Generic;

namespace SolidWorksAcpAddin.Acp
{
    public sealed class PromptImage
    {
        public string MimeType { get; private set; }
        public string Data { get; private set; }
        public string LocalPath { get; private set; }

        public static List<PromptImage> SaveAll(List<object> images, string directory)
        {
            var result = new List<PromptImage>();
            if (images == null || images.Count == 0) return result;
            if (images.Count > 6) throw new ArgumentException("每轮最多 6 张图片");
            System.IO.Directory.CreateDirectory(directory);
            foreach (var raw in images)
            {
                var entry = raw as IDictionary<string, object>;
                string mime = JsonHelper.GetString(entry, "mimeType", "").ToLowerInvariant();
                if (mime != "image/png" && mime != "image/jpeg" && mime != "image/webp" &&
                    mime != "image/gif" && mime != "image/bmp") throw new ArgumentException("不支持的图片格式");
                string data = JsonHelper.GetString(entry, "data", "").Trim();
                string prefix = "data:" + mime + ";base64,";
                if (data.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) data = data.Substring(prefix.Length);
                if (data.Length == 0 || data.Length > 4 * 1024 * 1024) throw new ArgumentException("图片为空或超过 3 MB");
                var bytes = Convert.FromBase64String(data);
                if (bytes.Length == 0) throw new ArgumentException("图片为空");
                string id = JsonHelper.GetString(entry, "id", Guid.NewGuid().ToString("N"));
                if (!Guid.TryParseExact(id, "N", out Guid key)) throw new ArgumentException("无效图片标识");
                string path = System.IO.Path.Combine(directory, key.ToString("N") + "." + mime.Substring(6));
                using (var file = new System.IO.FileStream(path, System.IO.FileMode.CreateNew))
                    file.Write(bytes, 0, bytes.Length);
                result.Add(new PromptImage { MimeType = mime, Data = data, LocalPath = path });
            }
            return result;
        }
    }

    public class SelectionContextSnapshot
    {
        public string capturedAt { get; set; }
        public string documentTitle { get; set; }
        public string documentPath { get; set; }
        public string documentType { get; set; }
        public string activeConfiguration { get; set; }
        public Dictionary<string, object> measurement { get; set; } = new Dictionary<string, object>();
        public List<SelectedEntityItem> items { get; set; } = new List<SelectedEntityItem>();

        public Dictionary<string, object> ToDictionary()
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var item in items ?? new List<SelectedEntityItem>())
            {
                list.Add(item.ToDictionary());
            }

            var dict = new Dictionary<string, object>
            {
                ["schema"] = "solidworks.selection.v2",
                ["capturedAt"] = capturedAt ?? DateTime.Now.ToString("o"),
                ["documentTitle"] = documentTitle ?? "",
                ["documentPath"] = documentPath ?? "",
                ["documentType"] = documentType ?? "None",
                ["activeConfiguration"] = activeConfiguration ?? "",
                ["selectionCount"] = list.Count,
                ["selections"] = list
            };
            if (measurement != null && measurement.Count > 0)
            {
                dict["measurement"] = measurement;
            }
            return dict;
        }
    }

    public class SelectedEntityItem
    {
        public int index { get; set; }
        public string kind { get; set; }             // Feature, Face, Edge, Vertex, Sketch, Component, Dimension, Other
        public string swSelectType { get; set; }
        public string name { get; set; }
        public string featureTypeName { get; set; }
        public string ownerFeatureName { get; set; }
        public string componentName { get; set; }
        public string referencedPath { get; set; }
        public bool? suppressed { get; set; }
        public List<string> parentFeatures { get; set; } = new List<string>();
        public List<string> childFeatures { get; set; } = new List<string>();
        public List<DimensionParamInfo> dimensions { get; set; } = new List<DimensionParamInfo>();
        public Dictionary<string, object> geometry { get; set; } = new Dictionary<string, object>();
        public string persistReferenceBase64 { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            var dims = new List<Dictionary<string, object>>();
            foreach (var d in dimensions ?? new List<DimensionParamInfo>())
            {
                dims.Add(d.ToDictionary());
            }

            var dict = new Dictionary<string, object>
            {
                ["index"] = index,
                ["kind"] = kind ?? "Other",
                ["swSelectType"] = swSelectType ?? "",
                ["name"] = name ?? ""
            };

            if (!string.IsNullOrEmpty(featureTypeName)) dict["featureTypeName"] = featureTypeName;
            if (!string.IsNullOrEmpty(ownerFeatureName)) dict["ownerFeatureName"] = ownerFeatureName;
            if (!string.IsNullOrEmpty(componentName)) dict["componentName"] = componentName;
            if (!string.IsNullOrEmpty(referencedPath)) dict["referencedPath"] = referencedPath;
            if (suppressed.HasValue) dict["suppressed"] = suppressed.Value;
            if (parentFeatures != null && parentFeatures.Count > 0) dict["parentFeatures"] = parentFeatures;
            if (childFeatures != null && childFeatures.Count > 0) dict["childFeatures"] = childFeatures;
            if (dims.Count > 0) dict["dimensions"] = dims;
            if (geometry != null && geometry.Count > 0) dict["geometry"] = geometry;
            if (!string.IsNullOrEmpty(persistReferenceBase64)) dict["persistRef"] = persistReferenceBase64;

            return dict;
        }
    }

    public class DimensionParamInfo
    {
        public string fullName { get; set; }
        public double value { get; set; }
        public string unit { get; set; }
        public double rawSystemValue { get; set; }
        public bool readOnly { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                ["name"] = fullName ?? "",
                ["value"] = Math.Round(value, 6),
                ["unit"] = unit ?? "",
                ["rawSystemValue"] = Math.Round(rawSystemValue, 8),
                ["readOnly"] = readOnly
            };
        }
    }

    public static class AcpPromptBuilder
    {
        public static void AppendImages(List<Dictionary<string, object>> blocks, List<PromptImage> images, bool native)
        {
            if (images == null || images.Count == 0) return;
            var instruction = blocks[blocks.Count - 1];
            foreach (var image in images)
            {
                if (native)
                    blocks.Add(new Dictionary<string, object>
                    {
                        ["type"] = "image", ["mimeType"] = image.MimeType, ["data"] = image.Data
                    });
                else instruction["text"] += "\n[附图路径: " + image.LocalPath + "]";
            }
        }

        /// <summary>
        /// Builds the ACP `session/prompt` content block array.
        /// When the connected ACP agent advertises `promptCapabilities.embeddedContext == true`,
        /// the SolidWorks selection snapshot is sent as a first-class ACP `resource` ContentBlock
        /// (`solidworks://selection/current`) AND referenced clearly.
        /// Otherwise, it gracefully falls back to embedding a structured `<solidworks_selection>` JSON block
        /// inside a standard `text` ContentBlock so every ACP CLI tool can consume it reliably.
        /// </summary>
        public static List<Dictionary<string, object>> BuildPromptBlocks(
            string userText,
            SelectionContextSnapshot selectionContext,
            bool agentSupportsEmbeddedContext,
            string priorHistoryContext = null, List<object> mentions = null, List<object> skills = null,
            List<object> webLinks = null)
        {
            var blocks = new List<Dictionary<string, object>>();
            bool hasSelection = selectionContext != null && selectionContext.items != null && selectionContext.items.Count > 0;

            string globalSkillScript = System.IO.Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
                @".agents\skills\solidworks-acp-ops\scripts\sw_ops.ps1");

            string hostOpsDirective =
                "[SolidWorks ACP 宿主环境准则]\n" +
                $"1. 本机已安装覆盖 SOLIDWORKS 全套 10 大原生人工操作域（文档/视图/选择、2D/3D草图与约束、三维特征建模/阵列镜像/参考几何/布尔、钣金建模与展开、全量尺寸/方程式/多配置/材质库/自定义属性、装配体插装/配合/爆炸图/干涉/BOM、二维工程图建图/视图/自动标注尺寸/中心线/技术要求/明细表、DXF/DWG/PDF/STEP/STL/IGES 导入导出与质量测量、原生 CAE 有限元静力/模态频率/屈曲/热分析/拓扑优化与 Motion 机构运动仿真、以及原生 SOLIDWORKS PDM 图文档检出/批量检入/数据卡变量/Where Used 引用追溯/工作流审批/库搜索与入库）的全局技能 `solidworks-acp-ops`。请直接调用其强类型封装脚本：`powershell -NoProfile -ExecutionPolicy Bypass -File \"{globalSkillScript}\" <action> [参数]`（首次使用可先查阅该技能的 `SKILL.md` 或运行 `list_capabilities`），严禁临时手写零散的 PowerShell/Python COM 脚本反复试探！\n";

            string historyPrefix = "";
            if (!string.IsNullOrWhiteSpace(priorHistoryContext))
            {
                historyPrefix = "\n[历史会话上下文衔接：以下是本会话先前的历史问答摘要，请保持上下文连贯继续响应]\n" + priorHistoryContext.Trim() + "\n";
            }

            if (skills != null && skills.Count > 0)
                hostOpsDirective += "\n请读取并遵循用户指定的 SKILL.md：\n<agent_skills>\n" +
                    JsonHelper.Serialize(skills) + "\n</agent_skills>\n";
            if (webLinks != null && webLinks.Count > 0)
                hostOpsDirective += "\n用户附加的网页链接（含缩写名称与完整原始 URL，访问或检索时请以完整 url 为准）：\n<web_links>\n" +
                    JsonHelper.Serialize(webLinks) + "\n</web_links>\n";
            if (mentions != null && mentions.Count > 0)
            {
                string json = JsonHelper.Serialize(mentions);
                hostOpsDirective += "\n用户明确引用的 SolidWorks 对象（尺寸请优先直接读取，长度单位 mm）：\n";
                if (agentSupportsEmbeddedContext)
                {
                    blocks.Add(new Dictionary<string, object>
                    {
                        ["type"] = "resource",
                        ["resource"] = new Dictionary<string, object>
                        {
                            ["uri"] = "solidworks://mentions/current",
                            ["mimeType"] = "application/json", ["text"] = json
                        }
                    });
                    hostOpsDirective += "solidworks://mentions/current\n";
                }
                else hostOpsDirective += "<solidworks_mentions>\n" + json + "\n</solidworks_mentions>\n";
            }

            if (hasSelection)
            {
                string selectionJson = JsonHelper.Serialize(selectionContext.ToDictionary());
                string docSegment = string.IsNullOrWhiteSpace(selectionContext.documentTitle)
                    ? "active"
                    : Uri.EscapeDataString(selectionContext.documentTitle);
                string resourceUri = "solidworks://document/" + docSegment + "/selection";

                string directAnswerRule =
                    hostOpsDirective +
                    "2. 当前选中对象的实时测量与特征上下文已由进程内插件提取就绪（单位：长度 mm、角度 deg、面积 mm²，含特征/草图尺寸、包围盒 sizeMm 长宽高、孔轴直径 diameterMm、边长及 IMeasure 多选间距/夹角）。若用户仅询问当前选中对象的尺寸或几何信息，请**直接读取已附加的上下文数据一步作答，不要调用任何外部脚本重复查询**！" +
                    historyPrefix;

                if (agentSupportsEmbeddedContext)
                {
                    blocks.Add(new Dictionary<string, object>
                    {
                        ["type"] = "resource",
                        ["resource"] = new Dictionary<string, object>
                        {
                            ["uri"] = resourceUri,
                            ["mimeType"] = "application/json",
                            ["text"] = selectionJson
                        }
                    });
                    blocks.Add(new Dictionary<string, object>
                    {
                        ["type"] = "text",
                        ["text"] = directAnswerRule + "\n\n用户指令：\n" + (userText ?? "")
                    });
                    return blocks;
                }
                else
                {
                    blocks.Add(new Dictionary<string, object>
                    {
                        ["type"] = "text",
                        ["text"] = directAnswerRule + "\n<solidworks_selection uri=\"" + resourceUri + "\">\n" + selectionJson + "\n</solidworks_selection>\n\n用户指令：\n" + (userText ?? "")
                    });
                    return blocks;
                }
            }

            blocks.Add(new Dictionary<string, object>
            {
                ["type"] = "text",
                ["text"] = hostOpsDirective + historyPrefix + "\n用户指令：\n" + (userText ?? "")
            });

            return blocks;
        }
    }
}
