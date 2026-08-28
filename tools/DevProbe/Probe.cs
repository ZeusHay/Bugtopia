using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HeartopiaMod.Plugins;

namespace DevProbe
{
    // Development console. Load it once and iterate on it instead of on bugtopia.dll: every rebuild
    // of the mod costs a restart plus a relogin plus walking back to wherever the bug lives, and a
    // plugin reload costs seconds.
    //
    // Two ways in:
    //   plugin.call  -> Call(method, argsJson), for driving it from the bridge
    //   Agent tab    -> a page with the same probes on buttons, for driving it by hand
    //
    // Reflection is used on purpose. The mod's AuraMono helpers are private, and IHostApi.Mod only
    // exposes the public surface, so anything interesting is reached with BindingFlags.NonPublic.
    // That is exactly what a probe is for: it does not have to be clean, it has to answer a question
    // before the next rebuild.
    public sealed class Probe : IBugtopiaPlugin
    {
        private IHostApi host;
        private IPluginLabel resultLine;
        private string lastResult = "(nothing yet)";

        public void Load(IHostApi api)
        {
            this.host = api;
            this.host.Log("DevProbe loaded.");
            this.BuildPage();
        }

        public void Tick()
        {
        }

        public void Unload()
        {
        }

        private void BuildPage()
        {
            IPluginPage page = this.host.Ui.AddPage("Dev Probe");
            if (page == null)
            {
                return;
            }

            page.AddNote("Scratch probes. Edit tools/DevProbe, rebuild, plugin.load with the same id.");

            page.AddButton("Probe recipe icon (first visible recipe)", () =>
            {
                this.Set(this.ProbeRecipeIcon(null));
            });

            page.AddButton("Dump NetCook state", () =>
            {
                this.Set(this.DumpNetCookState());
            });

            this.resultLine = page.AddLabel(this.lastResult);
        }

        private void Set(string text)
        {
            this.lastResult = text ?? "(null)";
            this.host.Log(this.lastResult);
            if (this.resultLine != null)
            {
                this.resultLine.SetText(this.lastResult);
            }
        }

        public string Call(string method, string argsJson)
        {
            try
            {
                switch (method)
                {
                    case "ping":
                        return Json("ok", "DevProbe alive");

                    case "iconName":
                        return this.ProbeRecipeIcon(ExtractInt(argsJson, "id"));

                    case "netcook":
                        return this.DumpNetCookState();

                    case "field":
                        return this.ReadModField(ExtractString(argsJson, "name"));

                    default:
                        return null;
                }
            }
            catch (Exception ex)
            {
                return Json("error", ex.GetType().Name + ": " + ex.Message);
            }
        }

        // Walks the same chain the mod's icon path walks, but reports every step instead of failing
        // closed. Answers: does TableData resolve, does GetIconId exist at arity 1, what does it
        // return for this recipe id.
        private string ProbeRecipeIcon(int? explicitId)
        {
            IMonoApi mono = this.host.Mono;
            StringBuilder sb = new StringBuilder();

            int id = explicitId ?? this.FirstVisibleRecipeId();
            sb.Append("recipeId=").Append(id.ToString(CultureInfo.InvariantCulture));

            if (id <= 0)
            {
                return sb.Append(" | no recipe id available (open the RECIPE dropdown first)").ToString();
            }

            IntPtr tableData = mono.FindClass("EcsClient.TableData");
            if (tableData == IntPtr.Zero)
            {
                tableData = mono.FindClass("TableData");
            }
            sb.Append(" | TableData=").Append(tableData != IntPtr.Zero ? "ok" : "MISSING");
            if (tableData == IntPtr.Zero)
            {
                return sb.ToString();
            }

            for (int arity = 0; arity <= 3; arity++)
            {
                IntPtr m = mono.FindMethod(tableData, "GetIconId", arity);
                sb.Append(" | GetIconId(").Append(arity).Append(")=").Append(m != IntPtr.Zero ? "ok" : "-");
            }

            IntPtr method = mono.FindMethod(tableData, "GetIconId", 1);
            if (method == IntPtr.Zero)
            {
                return sb.Append(" | cannot invoke").ToString();
            }

            // Boxing the int through the mod is not available here, so hand the arg the way the
            // host's own invokes do: a pointer to the value. IMonoApi.Invoke takes IntPtr[].
            IntPtr result;
            string error;
            unsafe
            {
                int arg = id;
                IntPtr[] args = new IntPtr[] { (IntPtr)(&arg) };
                if (!mono.Invoke(method, IntPtr.Zero, args, out result, out error))
                {
                    return sb.Append(" | invoke FAILED: ").Append(error).ToString();
                }
            }

            sb.Append(" | ret=").Append(result != IntPtr.Zero ? "obj" : "null");
            if (result != IntPtr.Zero)
            {
                string s = mono.GetString(result);
                sb.Append(" | iconName='").Append(s ?? "<null>").Append("'");
            }

            return sb.ToString();
        }

        // The mod's recipe state is private; read it rather than guessing what the dropdown holds.
        private int FirstVisibleRecipeId()
        {
            object entries = this.ModField("netCookRecipeEntries");
            if (entries is System.Collections.IEnumerable list)
            {
                foreach (object kv in list)
                {
                    PropertyInfo keyProp = kv.GetType().GetProperty("Key");
                    if (keyProp != null)
                    {
                        return Convert.ToInt32(keyProp.GetValue(kv), CultureInfo.InvariantCulture);
                    }
                }
            }

            object selected = this.ModField("netCookRecipeId");
            return selected is int i ? i : 0;
        }

        private string DumpNetCookState()
        {
            string[] names =
            {
                "netCookCookerStaticId", "netCookCookerType", "netCookRecipeId",
                "netCookRecipeCacheCookerStaticId", "netCookRecipeCacheCookerType",
            };

            StringBuilder sb = new StringBuilder();
            foreach (string n in names)
            {
                sb.Append(n).Append('=').Append(this.ModField(n) ?? "?").Append("  ");
            }

            sb.Append("entries=").Append(Count(this.ModField("netCookRecipeEntries")));
            sb.Append(" visible=").Append(Count(this.ModField("netCookVisibleRecipeEntries")));
            sb.Append(" typeMap=").Append(Count(this.ModField("netCookRecipeCookerTypes")));
            sb.Append(" recents=").Append(Count(this.ModField("netCookRecentRecipeIds")));
            return sb.ToString();
        }

        private string ReadModField(string name)
        {
            object v = this.ModField(name);
            return Json(name, v == null ? "<null or missing>" : v.ToString());
        }

        private object ModField(string name)
        {
            object mod = this.host.Mod;
            if (mod == null || string.IsNullOrEmpty(name))
            {
                return null;
            }

            FieldInfo f = mod.GetType().GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            return f?.GetValue(mod);
        }

        private static int Count(object o)
        {
            if (o == null)
            {
                return -1;
            }

            PropertyInfo p = o.GetType().GetProperty("Count");
            return p != null ? Convert.ToInt32(p.GetValue(o), CultureInfo.InvariantCulture) : -1;
        }

        // Minimal JSON: the bridge hands argsJson through verbatim and only reads what comes back,
        // so a real serializer would be a dependency for nothing.
        private static string Json(string key, string value)
        {
            return "{\"" + key + "\":\"" + (value ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}";
        }

        private static int? ExtractInt(string json, string key)
        {
            string raw = ExtractRaw(json, key);
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : (int?)null;
        }

        private static string ExtractString(string json, string key)
        {
            return ExtractRaw(json, key)?.Trim('"');
        }

        private static string ExtractRaw(string json, string key)
        {
            if (string.IsNullOrEmpty(json))
            {
                return null;
            }

            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0)
            {
                return null;
            }

            i = json.IndexOf(':', i);
            if (i < 0)
            {
                return null;
            }

            int end = i + 1;
            while (end < json.Length && json[end] != ',' && json[end] != '}')
            {
                end++;
            }

            return json.Substring(i + 1, end - i - 1).Trim();
        }
    }
}
