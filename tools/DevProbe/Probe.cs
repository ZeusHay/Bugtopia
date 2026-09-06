using System;
using System.Collections.Generic;
using System.Diagnostics;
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

            page.AddButton("Probe world cache (stoves)", () =>
            {
                this.Set(this.ProbeWorldObjectCache(null));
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

                    case "cache":
                        return this.ProbeWorldObjectCache(ExtractString(argsJson, "type"));

                    case "cachesteps":
                        return this.ProbeCacheSteps();

                    case "findclass":
                        return this.ProbeFindClass();

                    case "e2e":
                        return this.ProbeCacheEndToEnd();

                    case "scantime":
                        return this.ProbeScanTime();

                    case "gatetime":
                        return this.ProbeGateTime();

                    case "cooktime":
                        return this.ProbeCookScanTime();

                    case "npctime":
                        return this.ProbeNpcRebuildTime();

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

        // Calls the mod's World Object Cache for a component type and reports what came back.
        // This is the whole point of the probe: proving the cache reads the game's registry without
        // rebuilding bugtopia.dll and restarting the game.
        private string ProbeWorldObjectCache(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
            {
                typeName = "XDTLevelAndEntity.Gameplay.Component.Homeland.CookBuildComponent, XDTLevelAndEntity";
            }

            object mod = this.host.Mod;
            if (mod == null)
            {
                return "mod unavailable";
            }

            MethodInfo m = mod.GetType().GetMethod("TryGetWorldObjects",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (m == null)
            {
                return "TryGetWorldObjects not found on the mod";
            }

            object results = new System.Collections.Generic.List<IntPtr>();
            object pins = new System.Collections.Generic.List<uint>();

            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            object ok;
            try
            {
                ok = m.Invoke(mod, new object[] { typeName, results, pins });
            }
            catch (Exception ex)
            {
                return "invoke threw: " + (ex.InnerException ?? ex).Message;
            }

            sw.Stop();
            int count = Count(results);

            // Ownership: the cache pins what it hands back, so the probe frees them itself.
            MethodInfo free = mod.GetType().GetMethod("FreeAuraMonoPins",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (free != null)
            {
                try { free.Invoke(null, new object[] { pins }); } catch { }
            }

            MethodInfo status = mod.GetType().GetMethod("GetWorldObjectCacheStatus",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            string cacheStatus = status != null ? (status.Invoke(mod, null) as string) : "?";

            string shortName = typeName.Split(',')[0];
            int dot = shortName.LastIndexOf('.');
            if (dot >= 0)
            {
                shortName = shortName.Substring(dot + 1);
            }

            return "type=" + shortName
                + " ok=" + ok
                + " count=" + count
                + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)
                + " | " + cacheStatus;
        }

        // Full chain, the way the fixed cache will do it: image -> EntityWorld class ->
        // GetComponentSystem(Type) -> ComponentSystem -> GetReadOnlyComponents -> count.
        // Running it here first means the next mod rebuild is the last one for this bug.
        private string ProbeCacheEndToEnd()
        {
            object mod = this.host.Mod;
            Type t = mod.GetType();
            BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            BindingFlags SF = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            StringBuilder sb = new StringBuilder();

            IMonoApi mono = this.host.Mono;

            IntPtr ewClass = mono.FindClass("XDTLevelAndEntity.Core.World.EntityWorld");
            sb.Append("EntityWorld=").Append(ewClass);
            if (ewClass == IntPtr.Zero)
            {
                return sb.Append(" | dead end").ToString();
            }

            IntPtr getSys = mono.FindMethod(ewClass, "GetComponentSystem", 1);
            sb.Append(" | GetComponentSystem(1)=").Append(getSys);
            if (getSys == IntPtr.Zero)
            {
                return sb.Append(" | dead end").ToString();
            }

            // Type object for the stove component, via the mod's own Type.GetType route.
            MethodInfo createByName = t.GetMethod("CreateMonoObjectByTypeName", F);
            FieldInfo strNew = t.GetField("auraMonoStringNew", SF);
            FieldInfo rootDomain = t.GetField("auraMonoRootDomain", F);
            FieldInfo typeGetType = t.GetField("auraMonoTypeGetTypeMethodPtr", F);

            const string STOVE = "XDTLevelAndEntity.Gameplay.Component.Homeland.CookBuildComponent, XDTLevelAndEntity";
            IntPtr typeObj = IntPtr.Zero;
            try
            {
                Delegate sn = strNew.GetValue(null) as Delegate;
                object dom = rootDomain.GetValue(mod);
                object nameStr = sn.DynamicInvoke(new object[] { dom, STOVE });
                IntPtr tg = (IntPtr)typeGetType.GetValue(mod);
                IntPtr res;
                string err;
                if (!mono.Invoke(tg, IntPtr.Zero, new IntPtr[] { (IntPtr)nameStr }, out res, out err))
                {
                    return sb.Append(" | Type.GetType failed: ").Append(err).ToString();
                }
                typeObj = res;
            }
            catch (Exception ex)
            {
                return sb.Append(" | Type.GetType threw ").Append((ex.InnerException ?? ex).Message).ToString();
            }

            sb.Append(" | typeObj=").Append(typeObj);
            if (typeObj == IntPtr.Zero)
            {
                return sb.Append(" | type not found, check assembly name").ToString();
            }

            IntPtr sysObj;
            string invErr;
            if (!mono.Invoke(getSys, IntPtr.Zero, new IntPtr[] { typeObj }, out sysObj, out invErr))
            {
                return sb.Append(" | GetComponentSystem failed: ").Append(invErr).ToString();
            }

            sb.Append(" | system=").Append(sysObj);
            if (sysObj == IntPtr.Zero)
            {
                return sb.Append(" | no system for this type yet").ToString();
            }

            IntPtr sysClass = IntPtr.Zero;
            FieldInfo objGetClass = t.GetField("auraMonoObjectGetClass", SF);
            try
            {
                Delegate g = objGetClass.GetValue(null) as Delegate;
                sysClass = (IntPtr)g.DynamicInvoke(new object[] { sysObj });
            }
            catch { }

            IntPtr readOnly = sysClass != IntPtr.Zero ? mono.FindMethod(sysClass, "GetReadOnlyComponents", 0) : IntPtr.Zero;
            sb.Append(" | GetReadOnlyComponents=").Append(readOnly);
            if (readOnly == IntPtr.Zero)
            {
                return sb.ToString();
            }

            IntPtr coll;
            if (!mono.Invoke(readOnly, sysObj, new IntPtr[0], out coll, out invErr))
            {
                return sb.Append(" | read failed: ").Append(invErr).ToString();
            }

            sb.Append(" | collection=").Append(coll);
            if (coll == IntPtr.Zero)
            {
                return sb.ToString();
            }

            using (IMonoObjects items = mono.EnumerateCollection(coll))
            {
                sb.Append(" | STOVES=").Append(items != null ? items.Count : -1);
            }

            return sb.ToString();
        }

        // Which resolver actually finds EntityWorld. The type's namespace says XDTLevelAndEntity
        // but the runtime reports it in the XDTDataAndProtocol image, so a resolver that infers the
        // image from the namespace looks in the wrong place.
        private string ProbeFindClass()
        {
            object mod = this.host.Mod;
            Type t = mod.GetType();
            BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            StringBuilder sb = new StringBuilder();

            const string NS = "XDTLevelAndEntity.Core.World";
            const string CLS = "EntityWorld";

            MethodInfo byFull = t.GetMethod("FindAuraMonoClassByFullName", F);
            if (byFull != null)
            {
                try { sb.Append("ByFullName=").Append(byFull.Invoke(mod, new object[] { NS + "." + CLS })); }
                catch (Exception ex) { sb.Append("ByFullName threw ").Append((ex.InnerException ?? ex).Message); }
            }

            MethodInfo across = t.GetMethod("FindAuraMonoClassAcrossLoadedAssemblies", F);
            if (across != null)
            {
                try { sb.Append(" | Across=").Append(across.Invoke(mod, new object[] { NS, CLS })); }
                catch (Exception ex) { sb.Append(" | Across threw ").Append((ex.InnerException ?? ex).Message); }
            }

            // Direct: image first, then class-from-name inside it.
            MethodInfo findImage = t.GetMethod("FindAuraMonoImage", F);
            FieldInfo classFromName = t.GetField("auraMonoClassFromName",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            foreach (string img in new[] { "XDTDataAndProtocol", "XDTLevelAndEntity" })
            {
                try
                {
                    object image = findImage.Invoke(mod, new object[] { new[] { img, img + ".dll" } });
                    sb.Append(" | img[").Append(img).Append("]=").Append(image);
                    if (classFromName != null && image is IntPtr ip && ip != IntPtr.Zero)
                    {
                        Delegate d = classFromName.GetValue(null) as Delegate;
                        if (d != null)
                        {
                            object k = d.DynamicInvoke(new object[] { ip, NS, CLS });
                            sb.Append(" cls=").Append(k);
                        }
                    }
                }
                catch (Exception ex) { sb.Append(" | ").Append(img).Append(" threw ").Append((ex.InnerException ?? ex).Message); }
            }

            return sb.ToString();
        }

        // Walks the cache's own resolution chain step by step and reports where it stops.
        // ok=False tells us nothing about WHICH link failed; this does.
        private string ProbeCacheSteps()
        {
            object mod = this.host.Mod;
            if (mod == null)
            {
                return "mod unavailable";
            }

            Type t = mod.GetType();
            BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            StringBuilder sb = new StringBuilder();

            FieldInfo typeGetType = t.GetField("auraMonoTypeGetTypeMethodPtr", F);
            object tg = typeGetType != null ? typeGetType.GetValue(mod) : null;
            sb.Append("Type.GetType ptr=").Append(tg == null ? "<field missing>" : tg.ToString());

            FieldInfo ewClass = t.GetField("worldObjectEntityWorldClass", F);
            sb.Append(" | EntityWorld class=").Append(ewClass != null ? ewClass.GetValue(mod) : "<missing>");

            FieldInfo gcs = t.GetField("worldObjectGetComponentSystemMethod", F);
            sb.Append(" | GetComponentSystem=").Append(gcs != null ? gcs.GetValue(mod) : "<missing>");

            // Force the resolve, then re-read, so we can tell "never tried" from "tried and failed".
            MethodInfo ensure = t.GetMethod("EnsureWorldObjectEntityWorldResolved", F);
            if (ensure != null)
            {
                object r;
                try { r = ensure.Invoke(mod, null); }
                catch (Exception ex) { r = "threw: " + (ex.InnerException ?? ex).Message; }
                sb.Append(" | Ensure()=").Append(r);
                sb.Append(" -> class=").Append(ewClass != null ? ewClass.GetValue(mod) : "?");
                sb.Append(" method=").Append(gcs != null ? gcs.GetValue(mod) : "?");
            }
            else
            {
                sb.Append(" | Ensure method not found");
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

        // Times RefreshCollectableScan in the live process. The mod's own FpsWatch can only blame
        // the whole back half of OnUpdate ("ou.noclip" is a Phase marker with no successor, so it
        // spans lines 858-1442), which is useless for deciding whether the new edge gate is the
        // cost. This calls the scan directly and reports the wall time plus what it produced.
        private string ProbeScanTime()
        {
            object mod = this.host.Mod;
            if (mod == null)
            {
                return Json("error", "mod unavailable");
            }

            MethodInfo scan = mod.GetType().GetMethod("RefreshCollectableScan",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            if (scan == null)
            {
                return Json("error", "RefreshCollectableScan not found");
            }

            StringBuilder sb = new StringBuilder();
            object edgeBefore = this.InvokeMod("GetWorldObjectEdgeCount");
            sb.Append("edges=").Append(edgeBefore == null ? "?" : edgeBefore.ToString());

            // Force the gate open so the measurement is of the WORK, not of the throttle.
            SetModField(mod, "mapResNextScanAt", 0f);
            SetModField(mod, "mapResEdgeFloorUntil", 0f);

            long[] samples = new long[3];
            for (int i = 0; i < samples.Length; i++)
            {
                SetModField(mod, "mapResNextScanAt", 0f);
                SetModField(mod, "mapResEdgeFloorUntil", 0f);
                Stopwatch sw = Stopwatch.StartNew();
                scan.Invoke(mod, null);
                sw.Stop();
                samples[i] = sw.ElapsedMilliseconds;
            }

            sb.Append(" | scanMs=");
            for (int i = 0; i < samples.Length; i++)
            {
                if (i > 0) { sb.Append('/'); }
                sb.Append(samples[i].ToString(CultureInfo.InvariantCulture));
            }

            sb.Append(" | entities=").Append(Count(this.ModField("mapResEntities")));
            sb.Append(" colds=").Append(Count(this.ModField("liveCollectableColds")));
            sb.Append(" | worldCache=").Append(this.InvokeMod("GetWorldObjectCacheStatus"));
            sb.Append(" | bagCache=").Append(this.InvokeMod("GetBackpackCacheStatus"));
            return Json("scantime", sb.ToString());
        }

        // Times the two gates the migration put on per-frame UI drivers. Both are supposed to be
        // near-free on the common path (watermark unchanged) and to pay a real scan only when the
        // game says the inventory moved. Reported separately: warm (nothing changed) and forced.
        private string ProbeGateTime()
        {
            object mod = this.host.Mod;
            if (mod == null)
            {
                return Json("error", "mod unavailable");
            }

            StringBuilder sb = new StringBuilder();
            sb.Append(Time("autoSellWarm", mod, "EnsureAutoSellBagItemsFresh", null));
            sb.Append(' ').Append(Time("transferWarm", mod, "EnsureTransferItemsFresh", null));

            // Forced: clear the throttle stamp and invalidate the watermark so the scan really runs.
            sb.Append(' ').Append(Time("autoSellCold", mod, "EnsureAutoSellBagItemsFresh", () =>
            {
                SetModField(mod, "autoSellBagItemsNextAllowedAt", 0f);
                SetModField(mod, "autoSellBagItemsSeq", -1L);
            }));
            sb.Append(' ').Append(Time("transferCold", mod, "EnsureTransferItemsFresh", () =>
            {
                SetModField(mod, "transferItemsNextAllowedAt", 0f);
                SetModField(mod, "transferItemsSeq", -1L);
            }));

            sb.Append(" | bagItems=").Append(Count(this.ModField("autoSellBagItems")));
            sb.Append(" transferItems=").Append(Count(this.ModField("transferItems")));
            sb.Append(" selIdx=").Append(this.ModField("selectedTransferIndex"));
            sb.Append(" batch=").Append(Count(this.ModField("transferBatch")));
            return Json("gatetime", sb.ToString());
        }

        private static string Time(string label, object mod, string method, Action before)
        {
            MethodInfo m = mod.GetType().GetMethod(method,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            if (m == null)
            {
                return label + "=<missing>";
            }

            try
            {
                if (before != null) { before(); }
                Stopwatch sw = Stopwatch.StartNew();
                m.Invoke(mod, null);
                sw.Stop();
                return label + "=" + sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + "ms";
            }
            catch (Exception ex)
            {
                return label + "=<" + ex.GetType().Name + ">";
            }
        }

        // Times the stove discovery sweep. The tab gate on it was justified by a cost measured
        // BEFORE the registry migration (1.5-2.5k AuraMono invokes); this re-measures it now that
        // the component list comes from the game's own dictionary.
        private string ProbeCookScanTime()
        {
            object mod = this.host.Mod;
            if (mod == null)
            {
                return Json("error", "mod unavailable");
            }

            MethodInfo resolve = null;
            foreach (MethodInfo m in mod.GetType().GetMethods(
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy))
            {
                if (m.Name != "TryResolveNetCookContextsFromCookBuildComponents") { continue; }
                if (m.GetParameters().Length == 3) { resolve = m; break; }
            }

            if (resolve == null)
            {
                return Json("error", "resolver not found");
            }

            Type listType = resolve.GetParameters()[0].ParameterType;
            StringBuilder sb = new StringBuilder();

            MethodInfo ready = mod.GetType().GetMethod("IsNetCookRuntimeCaptureReady",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            object[] readyArgs = new object[] { null };
            object readyOk = ready?.Invoke(mod, readyArgs);
            sb.Append("ready=").Append(readyOk).Append(" [").Append(readyArgs[0]).Append(']');

            for (int i = 0; i < 3; i++)
            {
                object list = Activator.CreateInstance(listType);
                object[] args = new object[] { list, false, null };
                Stopwatch sw = Stopwatch.StartNew();
                object ok = resolve.Invoke(mod, args);
                sw.Stop();
                sb.Append(" | ").Append(sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture))
                  .Append("ms ok=").Append(ok).Append(" n=").Append(Count(list));
            }

            return Json("cooktime", sb.ToString());
        }

        // Times the NPC list rebuild, to set an honest floor for its edge gate instead of guessing.
        private string ProbeNpcRebuildTime()
        {
            object mod = this.host.Mod;
            MethodInfo m = mod?.GetType().GetMethod("GetTeleportNpcEntries",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            if (m == null)
            {
                return Json("error", "GetTeleportNpcEntries not found");
            }

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 3; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                object list = m.Invoke(mod, new object[] { true });
                sw.Stop();
                if (i > 0) { sb.Append(" | "); }
                sb.Append(sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture))
                  .Append("ms n=").Append(Count(list));
            }

            sb.Append(" | status=").Append(this.ModField("npcTeleportStatus"));
            return Json("npctime", sb.ToString());
        }

        private object InvokeMod(string name)
        {
            object mod = this.host.Mod;
            MethodInfo m = mod?.GetType().GetMethod(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            try { return m?.Invoke(mod, null); }
            catch (Exception ex) { return "<" + ex.GetType().Name + ">"; }
        }

        private static void SetModField(object mod, string name, object value)
        {
            FieldInfo f = mod.GetType().GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            f?.SetValue(mod, value);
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
