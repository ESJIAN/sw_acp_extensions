using System;
using System.Collections;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace SolidWorksAcpAddin.Acp
{
    /// <summary>
    /// Uses .NET Framework GAC System.Web.Extensions JavaScriptSerializer
    /// to avoid any Newtonsoft.Json assembly version conflicts inside SolidWorks.
    /// </summary>
    public static class JsonHelper
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer
            {
                MaxJsonLength = int.MaxValue,
                RecursionLimit = 128
            };
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static Dictionary<string, object> DeserializeObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            return CreateSerializer().Deserialize<Dictionary<string, object>>(json);
        }

        public static object DeserializeAny(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            return CreateSerializer().DeserializeObject(json);
        }

        public static string GetString(IDictionary<string, object> dict, string key, string defaultValue = null)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null)
            {
                return defaultValue;
            }
            return Convert.ToString(val);
        }

        public static bool GetBool(IDictionary<string, object> dict, string key, bool defaultValue = false)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null)
            {
                return defaultValue;
            }
            if (val is bool b) return b;
            if (bool.TryParse(Convert.ToString(val), out bool parsed)) return parsed;
            return defaultValue;
        }

        public static int GetInt(IDictionary<string, object> dict, string key, int defaultValue = 0)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null)
            {
                return defaultValue;
            }
            if (val is int i) return i;
            if (int.TryParse(Convert.ToString(val), out int parsed)) return parsed;
            return defaultValue;
        }

        public static Dictionary<string, object> GetDict(IDictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null)
            {
                return null;
            }
            if (val is Dictionary<string, object> typed)
            {
                return typed;
            }
            if (val is IDictionary raw)
            {
                var copy = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (DictionaryEntry entry in raw)
                {
                    copy[Convert.ToString(entry.Key)] = entry.Value;
                }
                return copy;
            }
            return null;
        }

        public static List<object> GetList(IDictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null)
            {
                return null;
            }
            return ToObjectList(val);
        }

        public static List<object> ToObjectList(object val)
        {
            if (val == null) return null;
            if (val is List<object> list) return list;
            if (val is object[] arr) return new List<object>(arr);
            if (val is ArrayList arrayList)
            {
                var res = new List<object>(arrayList.Count);
                foreach (object item in arrayList) res.Add(item);
                return res;
            }
            if (val is IEnumerable enumerable && !(val is string) && !(val is IDictionary))
            {
                var res = new List<object>();
                foreach (object item in enumerable) res.Add(item);
                return res;
            }
            return null;
        }
    }
}
