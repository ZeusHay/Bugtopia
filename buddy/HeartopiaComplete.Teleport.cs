using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppInterop.Runtime.Runtime;
using System;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Serialization;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

using UnityObject = UnityEngine.Object;
using Il2CppType = Il2CppSystem.Type;
using Il2CppFieldInfo = Il2CppSystem.Reflection.FieldInfo;
using Il2CppMethodInfo = Il2CppSystem.Reflection.MethodInfo;
using Il2CppPropertyInfo = Il2CppSystem.Reflection.PropertyInfo;
using Il2CppBindingFlags = Il2CppSystem.Reflection.BindingFlags;
using Il2CppObject = Il2CppSystem.Object;
using Object = UnityEngine.Object;


namespace HeartopiaMod
{
    public partial class HeartopiaComplete
    {

        public void TeleportToLocationWithOffset(Vector3 targetPos, float offset)
        {
            GameObject p = GetPlayer();
            Vector3 final = targetPos;
            if (p != null)
            {
                Vector3 forward = p.transform.forward;
                final = targetPos - forward * offset;
            }
            this.TeleportToLocation(final);
        }

        public void TeleportDirectToLocation(Vector3 targetPos)
        {
            this.TeleportToLocation(targetPos);
            this.teleportFramesRemaining = Math.Min(this.teleportFramesRemaining, 10);
        }


        // Token: 0x06000023 RID: 35 RVA: 0x00006C80 File Offset: 0x00004E80
        private void TeleportToHome()
        {
            // Always resolve current home on demand so town switches do not reuse
            // a stale cached home position from the last room.
            this.RefreshAutoHomePosition(true);

            if (this.autoHomePositionValid)
            {
                this.TeleportToLocation(this.autoHomePosition);
                this.autoHomeStatus = "Home Ready";
                ModLogger.Msg($"[HOME] Teleported to auto home [{this.autoHomeNetId}]: {this.autoHomePosition}");
            }
            else
            {
                ModLogger.Msg("[HOME] Home position not set!");
                this.autoHomeStatus = "Auto home unavailable";
            }
        }

        private string NormalizeNpcTeleportName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }
            char[] array = name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
            return new string(array);
        }

        private IEnumerable<string> GetNpcTeleportLookupKeys(string name)
        {
            HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(name))
            {
                return hashSet;
            }

            Action<string> action = delegate (string candidate)
            {
                string text = this.NormalizeNpcTeleportName(candidate);
                if (!string.IsNullOrEmpty(text))
                {
                    hashSet.Add(text);
                }
            };

            action(name);
            int num = name.IndexOf('(');
            if (num > 0)
            {
                action(name.Substring(0, num).Trim());
            }

            action(name.Replace("Mrs.", string.Empty).Replace("Mr.", string.Empty).Trim());
            action(name.Replace("Baily", "Bailey"));
            action(name.Replace("Mrs.Joan", "Joan"));
            action(name.Replace("Massimo (Town)", "Massimo"));
            action(name.Replace("Ka Ching", "Kaching"));

            return hashSet;
        }

        private bool TryResolveNpcTeleportId(string label, Dictionary<string, int> idMap, out int npcId)
        {
            npcId = 0;
            if (idMap == null || idMap.Count == 0)
            {
                return false;
            }

            foreach (string key in this.GetNpcTeleportLookupKeys(label))
            {
                if (idMap.TryGetValue(key, out npcId))
                {
                    return true;
                }
            }

            return false;
        }

        private List<KeyValuePair<string, int>> GetNpcTeleportCandidates(Dictionary<string, int> idMap)
        {
            List<KeyValuePair<string, int>> candidates = new List<KeyValuePair<string, int>>();
            HashSet<int> seenIds = new HashSet<int>();
            if (idMap == null || idMap.Count == 0)
            {
                return candidates;
            }

            foreach (string preferredName in this.GetNpcTeleportPreferredNames())
            {
                int npcId;
                if (this.TryResolveNpcTeleportId(preferredName, idMap, out npcId) && seenIds.Add(npcId))
                {
                    candidates.Add(new KeyValuePair<string, int>(preferredName, npcId));
                }
            }

            if (this.cachedNpcTeleportIdNames != null && this.cachedNpcTeleportIdNames.Count > 0)
            {
                List<KeyValuePair<int, string>> discovered = this.cachedNpcTeleportIdNames.ToList();
                discovered.Sort((left, right) => string.Compare(left.Value, right.Value, StringComparison.OrdinalIgnoreCase));
                foreach (KeyValuePair<int, string> entry in discovered)
                {
                    if (entry.Key > 0 && seenIds.Add(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                    {
                        candidates.Add(new KeyValuePair<string, int>(entry.Value.Trim(), entry.Key));
                    }
                }
            }
            else
            {
                foreach (KeyValuePair<string, int> entry in idMap.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (entry.Value > 0 && seenIds.Add(entry.Value))
                    {
                        candidates.Add(new KeyValuePair<string, int>(entry.Key, entry.Value));
                    }
                }
            }

            return candidates;
        }

        private IEnumerable<string> GetNpcTeleportPreferredNames()
        {
            return this.npcTeleportPreferredNames ?? Array.Empty<string>();
        }

        private void AddOrUpdateNpcTeleportEntry(List<KeyValuePair<string, Vector3>> entries, Dictionary<string, int> indexByName, string rawName, Vector3 position)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return;
            }

            string text = rawName.Trim();
            string key = this.NormalizeNpcTeleportName(text);
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            int num;
            if (indexByName.TryGetValue(key, out num))
            {
                entries[num] = new KeyValuePair<string, Vector3>(entries[num].Key, position);
                return;
            }

            indexByName[key] = entries.Count;
            entries.Add(new KeyValuePair<string, Vector3>(text, position));
        }

        private Dictionary<string, int> GetNpcTeleportIdMap()
        {
            if (this.npcTeleportIdCacheReady && this.cachedNpcTeleportIds != null && this.cachedNpcTeleportIds.Count > 0)
            {
                this.LogNpcTeleportDebug("GetNpcTeleportIdMap: using cached ids count=" + this.cachedNpcTeleportIds.Count);
                return this.cachedNpcTeleportIds;
            }
            if (this.npcTeleportIdCacheReady && this.cachedNpcTeleportIds != null && this.cachedNpcTeleportIds.Count == 0 && Time.unscaledTime < this.nextNpcTeleportIdRetryTime)
            {
                this.LogNpcTeleportDebug("GetNpcTeleportIdMap: using cached empty ids until retry, status=" + this.npcTeleportIdResolveStatus);
                return this.cachedNpcTeleportIds;
            }

            Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Type type = this.FindLoadedType("TableData", "EcsClient.TableData");
            if (type == null)
            {
                Dictionary<string, int> monoDictionary = this.BuildNpcTeleportIdMapMono();
                this.cachedNpcTeleportIds = monoDictionary;
                this.npcTeleportIdCacheReady = true;
                this.nextNpcTeleportIdRetryTime = Time.unscaledTime + (monoDictionary.Count > 0 ? 30f : 5f);
                return this.cachedNpcTeleportIds;
            }

            try
            {
                Dictionary<int, string> idNames = new Dictionary<int, string>();
                object value = type.GetField("TableNpcs", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                IDictionary dictionary2 = value as IDictionary;
                if (dictionary2 != null)
                {
                    foreach (DictionaryEntry dictionaryEntry in dictionary2)
                    {
                        int num;
                        try
                        {
                            num = Convert.ToInt32(dictionaryEntry.Key);
                        }
                        catch
                        {
                            continue;
                        }

                        object value2 = dictionaryEntry.Value;
                        if (value2 == null)
                        {
                            continue;
                        }

                        object obj;
                        if (!this.TryGetObjectMember(value2, "name", out obj) || !(obj is string) || string.IsNullOrWhiteSpace((string)obj))
                        {
                            continue;
                        }

                        string key = this.NormalizeNpcTeleportName((string)obj);
                        if (!string.IsNullOrEmpty(key) && !dictionary.ContainsKey(key))
                        {
                            dictionary[key] = num;
                            idNames[num] = ((string)obj).Trim();
                        }
                    }
                }
                this.cachedNpcTeleportIdNames = idNames;
            }
            catch
            {
            }

            this.LogNpcTeleportDebug("Managed NPC id map count=" + dictionary.Count);
            if (dictionary.Count == 0)
            {
                Dictionary<string, int> monoDictionary = this.BuildNpcTeleportIdMapMono();
                if (monoDictionary.Count > 0)
                {
                    dictionary = monoDictionary;
                }
            }

            this.cachedNpcTeleportIds = dictionary;
            this.npcTeleportIdCacheReady = true;
            this.nextNpcTeleportIdRetryTime = (dictionary.Count > 0) ? (Time.unscaledTime + 30f) : (Time.unscaledTime + 5f);
            this.LogNpcTeleportDebug("Final NPC id map count=" + this.cachedNpcTeleportIds.Count + " status=" + this.npcTeleportIdResolveStatus);
            return this.cachedNpcTeleportIds;
        }

        private unsafe Dictionary<string, int> BuildNpcTeleportIdMapMono()
        {
            Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<int, string> idNames = new Dictionary<int, string>();
            this.LogNpcTeleportDebug("BuildNpcTeleportIdMapMono: reading TableData.TableNpcs", true);
            HashSet<string> targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string text in this.GetNpcTeleportPreferredNames())
            {
                foreach (string key in this.GetNpcTeleportLookupKeys(text))
                {
                    targets.Add(key);
                }
            }
            if (!this.EnsureAuraMonoApiReady() || !this.AttachAuraMonoThread() || auraMonoClassFromName == null || auraMonoRuntimeInvoke == null || auraMonoObjectUnbox == null)
            {
                this.npcTeleportIdResolveStatus = "Mono API not ready";
                this.LogNpcTeleportDebug(this.npcTeleportIdResolveStatus, true);
                return dictionary;
            }

            IntPtr ecsImage = this.FindAuraMonoImage(new string[]
            {
                "EcsClient",
                "EcsClient.dll"
            });
            if (ecsImage == IntPtr.Zero)
            {
                this.npcTeleportIdResolveStatus = "EcsClient image not found";
                this.LogNpcTeleportDebug(this.npcTeleportIdResolveStatus, true);
                return dictionary;
            }
            IntPtr tableDataClass = ecsImage != IntPtr.Zero ? auraMonoClassFromName(ecsImage, string.Empty, "TableData") : IntPtr.Zero;
            if (tableDataClass == IntPtr.Zero && ecsImage != IntPtr.Zero)
            {
                tableDataClass = auraMonoClassFromName(ecsImage, "EcsClient", "TableData");
            }
            if (tableDataClass == IntPtr.Zero)
            {
                this.npcTeleportIdResolveStatus = "TableData mono class not found";
                this.LogNpcTeleportDebug(this.npcTeleportIdResolveStatus, true);
                return dictionary;
            }

            IntPtr tableNpcsObj;
            if (!this.TryGetAuraMonoStaticObjectField(tableDataClass, "TableNpcs", out tableNpcsObj) || tableNpcsObj == IntPtr.Zero)
            {
                this.npcTeleportIdResolveStatus = "TableData.TableNpcs mono field unavailable";
                this.LogNpcTeleportDebug(this.npcTeleportIdResolveStatus, true);
                return dictionary;
            }

            int hits = 0;
            int inspected = 0;
            List<string> samples = new List<string>();
            List<IntPtr> items = new List<IntPtr>();
            // Pin the enumerated items: for a Dictionary they are freshly boxed KeyValuePairs
            // that nothing roots once they land in this raw-pointer list — an sgen GC pass
            // between enumeration and the reads below would move/collect them.
            List<uint> itemPins = new List<uint>();
            try
            {
                if (this.TryEnumerateAuraMonoCollectionItems(tableNpcsObj, items, itemPins))
                {
                    foreach (IntPtr itemObj in items)
                    {
                        inspected++;
                        int npcId;
                        string name;
                        if (!this.TryReadNpcTableEntryMono(itemObj, out npcId, out name))
                        {
                            continue;
                        }

                        string key = this.NormalizeNpcTeleportName(name);
                        if (!string.IsNullOrEmpty(key) && !dictionary.ContainsKey(key))
                        {
                            dictionary[key] = npcId;
                            idNames[npcId] = name.Trim();
                            hits++;
                            if (samples.Count < 8)
                            {
                                samples.Add(npcId + ":" + name);
                            }
                            targets.Remove(key);
                            if (targets.Count == 0)
                            {
                                break;
                            }
                        }
                    }
                }
                else
                {
                    this.npcTeleportIdResolveStatus = "TableData.TableNpcs mono enumeration failed";
                }
            }
            finally
            {
                FreeAuraMonoPins(itemPins);
            }

            foreach (string preferredName in this.GetNpcTeleportPreferredNames())
            {
                foreach (string preferredKey in this.GetNpcTeleportLookupKeys(preferredName))
                {
                    int npcId;
                    if (!string.IsNullOrEmpty(preferredKey) && dictionary.TryGetValue(preferredKey, out npcId) && !dictionary.ContainsKey(this.NormalizeNpcTeleportName(preferredName)))
                    {
                        dictionary[this.NormalizeNpcTeleportName(preferredName)] = npcId;
                    }
                }
            }

            this.npcTeleportIdResolveStatus = dictionary.Count > 0
                ? string.Format("Mono NPC ids: {0} match(es)", hits)
                : (string.IsNullOrEmpty(this.npcTeleportIdResolveStatus) ? "Mono TableNpcs returned 0 matches" : this.npcTeleportIdResolveStatus);
            this.cachedNpcTeleportIdNames = idNames;
            this.LogNpcTeleportDebug("Mono TableNpcs scan: inspected=" + inspected + " matches=" + hits + " missing=" + targets.Count + (samples.Count > 0 ? " samples=" + string.Join(", ", samples) : string.Empty) + " status=" + this.npcTeleportIdResolveStatus, true);
            return dictionary;
        }

        // Table static ids are <= 8 digits; anything larger is header/pointer garbage from a
        // bad boxed-struct read (the constant-371743616-id bug) — reject it instead of caching.
        private const int NpcTeleportMaxPlausibleId = 100000000;

        private bool TryReadNpcTableEntryMono(IntPtr itemObj, out int npcId, out string name)
        {
            npcId = 0;
            name = string.Empty;
            if (itemObj == IntPtr.Zero)
            {
                return false;
            }

            IntPtr valueObj = IntPtr.Zero;
            IntPtr keyObj = IntPtr.Zero;
            bool hasValue = this.TryGetMonoObjectMember(itemObj, "Value", out valueObj)
                || this.TryGetMonoObjectMember(itemObj, "value", out valueObj)
                || this.TryGetMonoObjectMember(itemObj, "_value", out valueObj);
            bool hasKey = this.TryGetMonoObjectMember(itemObj, "Key", out keyObj)
                || this.TryGetMonoObjectMember(itemObj, "key", out keyObj)
                || this.TryGetMonoObjectMember(itemObj, "_key", out keyObj);

            if (!hasValue || valueObj == IntPtr.Zero)
            {
                valueObj = itemObj;
            }

            // TableNpc.id (plain public int field on a class object) is the reliable source; the
            // KVP Key goes through boxed-struct member reads that used to return header garbage
            // (constant id 371743616 for every row) — keep it as a range-gated fallback only.
            this.TryGetMonoInt32Member(valueObj, "id", out npcId);
            if (npcId <= 0)
            {
                this.TryGetMonoInt32Member(valueObj, "Id", out npcId);
            }
            if ((npcId <= 0 || npcId >= NpcTeleportMaxPlausibleId) && hasKey && keyObj != IntPtr.Zero)
            {
                this.TryUnboxMonoInt32(keyObj, out npcId);
            }
            if (npcId <= 0 || npcId >= NpcTeleportMaxPlausibleId)
            {
                npcId = 0;
                return false;
            }

            return this.TryGetMonoStringMember(valueObj, "name", out name) && !string.IsNullOrWhiteSpace(name);
        }

        private void LogNpcTeleportDebug(string message, bool force = false)
        {
            if (!NpcTeleportDebugLogsEnabled)
            {
                return;
            }

            if (!force && Time.unscaledTime < this.nextNpcTeleportDebugLogTime)
            {
                return;
            }
            this.nextNpcTeleportDebugLogTime = Time.unscaledTime + 3f;
            ModLogger.Msg("[NpcTeleport] " + message);
        }

        private bool TryGetNpcNetIdViaClientService(int npcId, out uint netId)
        {
            netId = 0U;
            try
            {
                Type ecsServiceType = this.FindLoadedType("XDTDataAndProtocol.ProtocolService.EcsService", "EcsService");
                Type npcClientServiceType = this.FindLoadedType(
                    "ClientSystem.Npc.NpcClientService",
                    "XDTDataAndProtocol.ProtocolService.Npc.INpcClientService",
                    "NpcClientService",
                    "INpcClientService");
                if (ecsServiceType == null || npcClientServiceType == null)
                {
                    return false;
                }

                MethodInfo tryGetMethod = ecsServiceType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "TryGet" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
                if (tryGetMethod == null)
                {
                    return false;
                }

                object[] serviceArgs = new object[] { null, false };
                object serviceResult = tryGetMethod.MakeGenericMethod(npcClientServiceType).Invoke(null, serviceArgs);
                if (!(serviceResult is bool) || !(bool)serviceResult || serviceArgs[0] == null)
                {
                    return false;
                }

                object npcService = serviceArgs[0];
                MethodInfo tryGetNetIdMethod = npcService.GetType().GetMethod("TryGetNpcNetId", BindingFlags.Public | BindingFlags.Instance);
                if (tryGetNetIdMethod != null)
                {
                    object[] netIdArgs = new object[] { npcId, 0U };
                    object netIdResult = tryGetNetIdMethod.Invoke(npcService, netIdArgs);
                    if (netIdResult is bool && (bool)netIdResult && this.TryConvertToUInt(netIdArgs[1], out netId) && netId != 0U)
                    {
                        return true;
                    }
                }

                MethodInfo tryGetEntityMethod = npcService.GetType().GetMethod("TryGetNpcEntity", BindingFlags.Public | BindingFlags.Instance);
                if (tryGetEntityMethod == null)
                {
                    return false;
                }

                ParameterInfo[] parameters = tryGetEntityMethod.GetParameters();
                if (parameters.Length != 2 || !parameters[1].ParameterType.IsByRef)
                {
                    return false;
                }

                Type ecsEntityType = parameters[1].ParameterType.GetElementType();
                object[] entityArgs = new object[] { npcId, Activator.CreateInstance(ecsEntityType) };
                object entityResult = tryGetEntityMethod.Invoke(npcService, entityArgs);
                if (!(entityResult is bool) || !(bool)entityResult || entityArgs[1] == null)
                {
                    return false;
                }

                Type ecsEntityExtensionType = this.FindLoadedType("XD.GameGerm.Ecs.Boost.Extensions.EcsEntityExtensions", "EcsEntityExtensions");
                MethodInfo getNetIdMethod = ecsEntityExtensionType != null
                    ? ecsEntityExtensionType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .FirstOrDefault(m => m.Name == "GetNetId" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == ecsEntityType)
                    : null;
                if (getNetIdMethod == null)
                {
                    return false;
                }

                object value = getNetIdMethod.Invoke(null, new object[] { entityArgs[1] });
                return this.TryConvertToUInt(value, out netId) && netId != 0U;
            }
            catch
            {
                netId = 0U;
                return false;
            }
        }

        private bool TryGetLiveNpcPositionById(int npcId, out Vector3 position)
        {
            position = Vector3.zero;
            uint netId;
            if (this.TryGetNpcNetIdViaClientService(npcId, out netId) && this.TryGetEntityPositionByNetId(netId, out position))
            {
                return true;
            }
            return false;
        }

        // --- Live NPC position via MapSpotProtocolManager.TryGetMapSpotPosition (AuraMono) ---
        // 2026-07-09 update: map spots are keyed per scene (MapSpotKeyComponent(category, useId,
        // gameSceneId)) and TryGetMapSpotPosition grew a 4th GameSceneId param. Resolve the
        // 4-param signature first (3-param fallback for older builds), query the player's current
        // scene, then retry StarTown — the game itself keys TargetLevelId==0 NPC spots there.
        private IntPtr npcSpotPositionMethod = IntPtr.Zero;
        private int npcSpotPositionParamCount;
        private bool npcSpotPositionMethodUnavailable;
        private IntPtr npcSceneLevelIdField = IntPtr.Zero;
        private IntPtr npcSceneDataCenterVtable = IntPtr.Zero;
        private string npcTeleportMonoDiag = "not attempted";
        private string npcTeleportWorldCacheDiag = "not attempted";
        private readonly HashSet<string> npcTeleportLoggedErrors = new HashSet<string>(StringComparer.Ordinal);

        // Unconditional error reporter for NPC-teleport infrastructure failures — NOT gated by
        // NpcTeleportDebugLogsEnabled, so "list is empty" is diagnosable from a normal log.
        // Latched per distinct message so the per-NPC refresh loop cannot spam; callers keep
        // per-NPC detail in the diag fields and pass a stable message here.
        private void NpcTeleportError(string message)
        {
            if (this.npcTeleportLoggedErrors.Count > 32)
            {
                this.npcTeleportLoggedErrors.Clear();
            }
            if (this.npcTeleportLoggedErrors.Add(message))
            {
                ModLogger.Msg("[NpcTeleport] ERROR: " + message);
            }
        }

        private bool TryEnsureNpcSpotPositionMethod()
        {
            if (this.npcSpotPositionMethod != IntPtr.Zero)
            {
                return true;
            }
            if (this.npcSpotPositionMethodUnavailable)
            {
                return false; // class was found but the method wasn't — permanent until a game update
            }

            IntPtr dataImage = this.FindAuraMonoImage(new string[]
            {
                "XDTDataAndProtocol",
                "XDTDataAndProtocol.dll"
            });
            IntPtr protocolClass = dataImage != IntPtr.Zero ? auraMonoClassFromName(dataImage, "XDTDataAndProtocol.ProtocolService.MapSpot", "MapSpotProtocolManager") : IntPtr.Zero;
            if (protocolClass == IntPtr.Zero)
            {
                protocolClass = this.FindAuraMonoClassAcrossLoadedAssemblies("XDTDataAndProtocol.ProtocolService.MapSpot", "MapSpotProtocolManager");
            }
            if (protocolClass == IntPtr.Zero)
            {
                this.npcTeleportMonoDiag = "MapSpotProtocolManager class not found (Mono image not loaded yet?)";
                this.NpcTeleportError(this.npcTeleportMonoDiag);
                return false; // retry later — the image may not be loaded yet
            }

            IntPtr methodPtr = auraMonoClassGetMethodFromName(protocolClass, "TryGetMapSpotPosition", 4);
            int paramCount = 4;
            if (methodPtr == IntPtr.Zero)
            {
                methodPtr = auraMonoClassGetMethodFromName(protocolClass, "TryGetMapSpotPosition", 3);
                paramCount = 3;
            }
            if (methodPtr == IntPtr.Zero)
            {
                this.npcSpotPositionMethodUnavailable = true;
                this.npcTeleportMonoDiag = "TryGetMapSpotPosition not found with 4 or 3 params — game API changed, re-check the MapSpotProtocolManager dump";
                this.NpcTeleportError(this.npcTeleportMonoDiag);
                return false;
            }

            this.npcSpotPositionMethod = methodPtr;
            this.npcSpotPositionParamCount = paramCount;
            ModLogger.Msg("[NpcTeleport] TryGetMapSpotPosition resolved, paramCount=" + paramCount);
            return true;
        }

        // DataCenter.LevelId (static RoomLevelId field) -> GameSceneId, replicating the game's
        // LevelConst.ToGameSceneId switch + the GetMaxMapGameSceneId StarTown default.
        private unsafe int ResolveCurrentNpcGameSceneId()
        {
            try
            {
                if (auraMonoClassGetFieldFromName == null || auraMonoClassVtable == null || auraMonoFieldStaticGetValue == null || this.auraMonoRootDomain == IntPtr.Zero)
                {
                    return GameSceneIdStarTown;
                }
                // Raw static read below — refuse before the game is loaded (uncatchable AV, see
                // AuraMonoStaticFieldReadsAllowed). This one is reachable from the UGUI shell's
                // build-time Teleport seeding, so it would have been the next login crash — hence
                // the stricter IsGameDataQueryable (world up, not just "an image resolved").
                // DataCenter.LevelId is meaningless without a world anyway; the StarTown fallback
                // below is the same answer the read would produce.
                if (!this.IsGameDataQueryable)
                {
                    return GameSceneIdStarTown;
                }
                if (this.npcSceneLevelIdField == IntPtr.Zero || this.npcSceneDataCenterVtable == IntPtr.Zero)
                {
                    IntPtr image = this.FindAuraMonoImage(new string[]
                    {
                        "XDTDataAndProtocol",
                        "XDTDataAndProtocol.dll"
                    });
                    IntPtr classPtr = image != IntPtr.Zero ? auraMonoClassFromName(image, "XDTDataAndProtocol.ComponentsData", "DataCenter") : IntPtr.Zero;
                    if (classPtr == IntPtr.Zero)
                    {
                        classPtr = this.FindAuraMonoClassAcrossLoadedAssemblies("XDTDataAndProtocol.ComponentsData", "DataCenter");
                    }
                    if (classPtr == IntPtr.Zero)
                    {
                        this.NpcTeleportError("DataCenter class not found — falling back to StarTown scene for map-spot lookups");
                        return GameSceneIdStarTown;
                    }
                    IntPtr fieldPtr = auraMonoClassGetFieldFromName(classPtr, "LevelId");
                    IntPtr vtable = IntPtr.Zero;
                    if (fieldPtr != IntPtr.Zero)
                    {
                        // Vtable of the class that DECLARES LevelId (see TryGetAuraMonoStaticFieldVtable);
                        // both are cached together below, so this validates the cached pair.
                        this.TryGetAuraMonoStaticFieldVtable(fieldPtr, out vtable);
                    }
                    if (fieldPtr == IntPtr.Zero || vtable == IntPtr.Zero)
                    {
                        this.NpcTeleportError("DataCenter.LevelId field not found — falling back to StarTown scene for map-spot lookups");
                        return GameSceneIdStarTown;
                    }
                    this.npcSceneLevelIdField = fieldPtr;
                    this.npcSceneDataCenterVtable = vtable;
                }

                int levelId = 0;
                auraMonoFieldStaticGetValue(this.npcSceneDataCenterVtable, this.npcSceneLevelIdField, (IntPtr)(&levelId));
                switch (levelId)
                {
                    case 1:   // RoomLevelId.StarTown
                    case 100: // RoomLevelId.BluePrintRoom
                        return GameSceneIdStarTown;
                    case 2: return 2; // MusicRoom
                    case 3: return 3; // SeaWorld
                    case 4: return 5; // BuildCompetition
                    case 5: return 6; // BuildCompetitionView
                    case 6: return 8; // SystemPartyFestival
                    default:
                        return GameSceneIdStarTown; // TargetLevelId==0 spots are keyed StarTown by the game
                }
            }
            catch (Exception ex)
            {
                this.NpcTeleportError("current-scene resolve failed: " + ex.Message + " — falling back to StarTown");
                return GameSceneIdStarTown;
            }
        }

        private unsafe bool TryGetLiveNpcPositionByIdMono(int npcId, out Vector3 position)
        {
            position = Vector3.zero;
            if (npcId <= 0)
            {
                return false;
            }
            if (!this.EnsureAuraMonoApiReady() || !this.AttachAuraMonoThread() || auraMonoClassFromName == null || auraMonoClassGetMethodFromName == null || auraMonoRuntimeInvoke == null)
            {
                this.npcTeleportMonoDiag = "AuraMono API not ready for map-spot position lookup";
                this.NpcTeleportError(this.npcTeleportMonoDiag);
                return false;
            }
            if (!this.TryEnsureNpcSpotPositionMethod())
            {
                return false;
            }

            int sceneId = this.npcSpotPositionParamCount >= 4 ? this.ResolveCurrentNpcGameSceneId() : GameSceneIdStarTown;
            if (this.TryInvokeNpcSpotPosition(npcId, sceneId, out position))
            {
                return true;
            }
            if (this.npcSpotPositionParamCount >= 4 && sceneId != GameSceneIdStarTown && this.TryInvokeNpcSpotPosition(npcId, GameSceneIdStarTown, out position))
            {
                return true;
            }

            this.npcTeleportMonoDiag = "no map spot (last npcId=" + npcId + ", scene=" + sceneId + ")";
            return false;
        }

        private unsafe bool TryInvokeNpcSpotPosition(int npcId, int gameSceneId, out Vector3 position)
        {
            position = Vector3.zero;
            int npcSpotEnum = 2; // SpotEnum.Npc
            int useId = npcId;
            int sceneId = gameSceneId;
            Vector3 resolvedPosition = Vector3.zero;
            IntPtr exc = IntPtr.Zero;
            IntPtr* args = stackalloc IntPtr[4];
            args[0] = (IntPtr)(&npcSpotEnum);
            args[1] = (IntPtr)(&useId);
            args[2] = (IntPtr)(&resolvedPosition); // out Vector3 -> pointer to real 12-byte storage
            args[3] = (IntPtr)(&sceneId);          // extra slot is ignored by the legacy 3-param signature
            IntPtr boxedResult = auraMonoRuntimeInvoke(this.npcSpotPositionMethod, IntPtr.Zero, (IntPtr)args, ref exc);
            if (exc != IntPtr.Zero)
            {
                this.npcTeleportMonoDiag = "TryGetMapSpotPosition threw (npcId=" + npcId + ", scene=" + gameSceneId + ")";
                this.NpcTeleportError("TryGetMapSpotPosition threw a Mono exception (scene=" + gameSceneId + ")");
                return false;
            }
            if (boxedResult == IntPtr.Zero || !this.TryUnboxMonoBoolean(boxedResult, out bool ok))
            {
                this.npcTeleportMonoDiag = "TryGetMapSpotPosition result unreadable (npcId=" + npcId + ")";
                this.NpcTeleportError("TryGetMapSpotPosition returned an unreadable result");
                return false;
            }
            if (!ok)
            {
                return false;
            }

            position = resolvedPosition;
            return position != Vector3.zero;
        }

        private bool TryReadNpcTeleportIntMember(object obj, out int value, params string[] memberNames)
        {
            value = 0;
            if (obj == null || memberNames == null)
            {
                return false;
            }

            foreach (string memberName in memberNames)
            {
                try
                {
                    object raw;
                    if (this.TryGetObjectMember(obj, memberName, out raw) && raw != null)
                    {
                        value = Convert.ToInt32(raw);
                        return true;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private bool TryReadNpcTeleportStringMember(object obj, out string value, params string[] memberNames)
        {
            value = string.Empty;
            if (obj == null || memberNames == null)
            {
                return false;
            }

            foreach (string memberName in memberNames)
            {
                try
                {
                    object raw;
                    if (this.TryGetObjectMember(obj, memberName, out raw) && raw != null)
                    {
                        string text = raw.ToString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            value = text.Trim();
                            return true;
                        }
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private string ResolvePreferredNpcTeleportLabel(string liveNpcName)
        {
            foreach (string preferredName in this.GetNpcTeleportPreferredNames())
            {
                foreach (string key in this.GetNpcTeleportLookupKeys(preferredName))
                {
                    foreach (string liveKey in this.GetNpcTeleportLookupKeys(liveNpcName))
                    {
                        if (string.Equals(key, liveKey, StringComparison.OrdinalIgnoreCase))
                        {
                            return preferredName;
                        }
                    }
                }
            }

            return liveNpcName;
        }

        // NPCs come straight out of the game's own registry. NpcComponent is an EntityComponent
        // (NpcComponent -> BaseActorComponent -> ViewComponent -> EntityComponent), never a
        // UnityEngine.Object, so the FindObjectsOfType scan that used to live here could not have
        // worked on any build: the interop folder ships no XDT* assembly, so Il2CppType.GetType
        // returned null and the whole path logged "scan off" forever.
        //
        // EntityWorld.GetComponentSystem(typeof(NpcComponent)) hands back the ComponentSystem whose
        // _components : Dictionary<uint, EntityComponent> the game maintains on every add and
        // remove. Nothing here scans the scene and nothing is copied.
        //
        // BY CLASS, NOT BY NAME. The first cut of this went through TryGetWorldObjects, which
        // resolves the type with Type.GetType(assemblyQualifiedName) inside the embedded Mono
        // domain. Measured in the running game: that returned null for every candidate token and the
        // reader reported "registry unavailable" forever, while the map-spot half kept the list
        // populated — so the panel looked fine and the live half was simply dead.
        //
        // TryResolveAuraMonoClassAnySpelling sweeps every loaded image for the class instead of
        // trusting an assembly token, and TryGetWorldObjectsByClass turns that class into the
        // System.Type GetComponentSystem wants via mono_class_get_type. It is the same route the
        // shared component primitive already uses for every other feature.
        private const string NpcTeleportComponentTypeName =
            "XDTLevelAndEntity.Gameplay.Component.Npc.NpcComponent";

        private IntPtr npcTeleportComponentClass = IntPtr.Zero;
        private int npcTeleportComponentClassEpoch = -1;

        private int PopulateLiveNpcEntriesFromWorldCache(
            List<KeyValuePair<string, Vector3>> entries, Dictionary<string, int> indexByName)
        {
            List<IntPtr> components = new List<IntPtr>(64);
            List<uint> pins = new List<uint>(64);
            int liveMatches = 0;

            try
            {
                // The class pointer is stable for the life of the image; the epoch guards a reload.
                if (this.npcTeleportComponentClassEpoch != auraMonoWorldEpoch)
                {
                    this.npcTeleportComponentClass = IntPtr.Zero;
                    this.npcTeleportComponentClassEpoch = auraMonoWorldEpoch;
                }

                if (this.npcTeleportComponentClass == IntPtr.Zero
                    && this.TryResolveAuraMonoClassAnySpelling(NpcTeleportComponentTypeName, out IntPtr npcClass, out _))
                {
                    this.npcTeleportComponentClass = npcClass;
                }

                if (this.npcTeleportComponentClass == IntPtr.Zero)
                {
                    this.npcTeleportWorldCacheDiag = "NpcComponent unresolved in every loaded image";
                    return 0;
                }

                if (!this.TryGetWorldObjectsByClass(this.npcTeleportComponentClass, components, pins))
                {
                    // False here is "nothing to read": either no NPC is streamed, or AuraMono is
                    // down. It is NOT "no such type" — the class already resolved above.
                    this.npcTeleportWorldCacheDiag = "registry empty (no NPC streamed)";
                    return 0;
                }

                int seen = components.Count;

                for (int i = 0; i < components.Count; i++)
                {
                    IntPtr npcObj = components[i];
                    if (npcObj == IntPtr.Zero)
                    {
                        continue;
                    }

                    // Entity.position returns Vector3.zero when transformComponent or its hierarchy
                    // is null, i.e. a component registered before its view was placed. Zero would
                    // warp the player to the world origin, so it is a miss, not a position.
                    Vector3 position;
                    if (!this.TryGetMonoVector3Member(npcObj, "position", out position)
                        || position == Vector3.zero)
                    {
                        continue;
                    }

                    // staticId keys the table map the mod already built, and costs one invoke.
                    // npcName runs TableData.GetNpc(staticId).name, so it is only worth paying for
                    // when the id resolves to no known label.
                    string label = null;
                    int staticId;
                    string tableName;
                    if (this.TryGetMonoInt32Member(npcObj, "staticId", out staticId) && staticId > 0
                        && this.cachedNpcTeleportIdNames != null
                        && this.cachedNpcTeleportIdNames.TryGetValue(staticId, out tableName)
                        && !string.IsNullOrWhiteSpace(tableName))
                    {
                        label = this.ResolvePreferredNpcTeleportLabel(tableName);
                    }

                    if (string.IsNullOrWhiteSpace(label))
                    {
                        string liveName;
                        if (!this.TryGetMonoStringMember(npcObj, "npcName", out liveName)
                            || string.IsNullOrWhiteSpace(liveName))
                        {
                            continue;
                        }

                        label = this.ResolvePreferredNpcTeleportLabel(liveName);
                    }

                    this.AddOrUpdateNpcTeleportEntry(entries, indexByName, label, position);
                    liveMatches++;
                }

                this.npcTeleportWorldCacheDiag = "registry=" + seen + " placed=" + liveMatches;
            }
            catch (Exception ex)
            {
                this.npcTeleportWorldCacheDiag = "exception: " + ex.Message;
                this.NpcTeleportError("registry NPC read exception: " + ex.Message);
            }
            finally
            {
                FreeAuraMonoPins(pins);
            }

            return liveMatches;
        }


        private List<KeyValuePair<string, Vector3>> GetTeleportNpcEntries(bool forceRefresh = false)
        {
            if (!forceRefresh)
            {
                return this.cachedNpcTeleportEntries ?? new List<KeyValuePair<string, Vector3>>();
            }

            if (!NpcTeleportLiveLocationEnabled)
            {
                this.npcTeleportStatus = "NPC teleport disabled";
                this.cachedNpcTeleportEntries = new List<KeyValuePair<string, Vector3>>();
                return this.cachedNpcTeleportEntries;
            }

            if (GetPlayer() == null)
            {
                this.npcTeleportStatus = "Not Ready";
                this.cachedNpcTeleportEntries = new List<KeyValuePair<string, Vector3>>();
                this.LogNpcTeleportDebug("GetTeleportNpcEntries: player not ready");
                return this.cachedNpcTeleportEntries;
            }

            List<KeyValuePair<string, Vector3>> list = new List<KeyValuePair<string, Vector3>>();
            Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            this.npcTeleportMonoDiag = "not attempted";
            this.npcTeleportWorldCacheDiag = "not attempted";

            // ORDER IS LOAD-BEARING, twice over.
            //
            // 1. The table map comes first because the registry reader turns a live staticId into a
            //    label through cachedNpcTeleportIdNames, and only GetNpcTeleportIdMap fills it.
            // 2. The registry read comes LAST because AddOrUpdateNpcTeleportEntry overwrites an
            //    existing key: whoever runs last wins. The map spot is where an NPC is SUPPOSED to
            //    be and is the only answer for the table NPCs the client never streamed; the
            //    registry is where it actually IS. Live has to overwrite the spot, not the reverse.
            Dictionary<string, int> npcTeleportIdMap = this.GetNpcTeleportIdMap();
            this.LogNpcTeleportDebug("GetTeleportNpcEntries: idMapCount=" + npcTeleportIdMap.Count + " cacheReady=" + this.npcTeleportIdCacheReady + " resolveStatus=" + this.npcTeleportIdResolveStatus);
            List<KeyValuePair<string, int>> npcCandidates = this.GetNpcTeleportCandidates(npcTeleportIdMap);
            int resolvedIds = 0;
            int spotMatches = 0;
            int totalTargets = npcCandidates.Count;
            foreach (KeyValuePair<string, int> npcCandidate in npcCandidates)
            {
                if (npcCandidate.Value <= 0)
                {
                    continue;
                }
                resolvedIds++;
                Vector3 vector;
                if (this.TryGetLiveNpcPositionById(npcCandidate.Value, out vector) || this.TryGetLiveNpcPositionByIdMono(npcCandidate.Value, out vector))
                {
                    this.AddOrUpdateNpcTeleportEntry(list, dictionary, npcCandidate.Key, vector);
                    spotMatches++;
                }
            }

            int liveMatches = this.PopulateLiveNpcEntriesFromWorldCache(list, dictionary);

            this.cachedNpcTeleportEntries = list;
            this.npcTeleportStatus = (list.Count > 0)
                ? string.Format("NPCs: {0}/{1} ({2} live)", list.Count, totalTargets, liveMatches)
                : (resolvedIds > 0
                    ? string.Format("No NPC positions found ({0}/{1} ids resolved)", resolvedIds, totalTargets)
                    : ("No NPC ids resolved" + (string.IsNullOrEmpty(this.npcTeleportIdResolveStatus) ? string.Empty : (" [" + this.npcTeleportIdResolveStatus + "]"))));
            // Refresh is user-triggered (button click), so one unconditional summary line per
            // refresh keeps empty results diagnosable without the NpcTeleportDebugLogsEnabled build.
            ModLogger.Msg("[NpcTeleport] refresh: entries=" + list.Count + "/" + totalTargets
                + " spots=" + spotMatches + " live=" + liveMatches
                + " idsResolved=" + resolvedIds
                + " registry=[" + this.npcTeleportWorldCacheDiag + "]"
                + " monoPath=[" + this.npcTeleportMonoDiag + "]"
                + (string.IsNullOrEmpty(this.npcTeleportIdResolveStatus) ? string.Empty : " idResolve=[" + this.npcTeleportIdResolveStatus + "]"));
            this.LogNpcTeleportDebug("GetTeleportNpcEntries: built entries count=" + list.Count + " resolvedIds=" + resolvedIds + " spots=" + spotMatches + " live=" + liveMatches + " status=" + this.npcTeleportStatus);
            return this.cachedNpcTeleportEntries;
        }

        // --- Game-native teleport (EntityHelper.AutoMoveTransfer / TransferAndLookAtForEditor) ---
        // Warps the self-player via the game's OWN Mono API (checkCollision=false, server-syncs itself
        // through BasePlayerComponent.TrySendSelfTransform) instead of Harmony-patching
        // Transform.set_position (an anti-cheat-detectable module .text patch — surface #4, removed).
        // AuraMono-invoke, mirrors TryVehicleTeleportSendTransform in VehicleTeleportFeature.cs. The
        // warp is the primary path; callers keep only a short direct-write settle nudge
        // (SyncTeleportPosition — plain transform writes for a few frames, not a patch).
        private IntPtr gameTeleportAutoMoveMethod = IntPtr.Zero;
        private IntPtr gameTeleportLookAtEditorMethod = IntPtr.Zero;

        private bool TryEnsureGameTeleportMethods()
        {
            if (this.gameTeleportAutoMoveMethod != IntPtr.Zero)
            {
                return true;
            }
            IntPtr cls = this.FindAuraMonoClassByFullName("XDTLevelAndEntity.Utils.EntityHelper");
            if (cls == IntPtr.Zero)
            {
                return false; // Mono image not ready yet — retry on the next teleport
            }
            this.gameTeleportAutoMoveMethod = this.FindAuraMonoMethodOnHierarchy(cls, "AutoMoveTransfer", 1);
            this.gameTeleportLookAtEditorMethod = this.FindAuraMonoMethodOnHierarchy(cls, "TransferAndLookAtForEditor", 2);
            return this.gameTeleportAutoMoveMethod != IntPtr.Zero;
        }

        private unsafe bool TryGameTeleportAuraMono(Vector3 target, bool hasRot, Quaternion rot)
        {
            if (!this.EnsureAuraMonoApiReady() || !this.AttachAuraMonoThread() || auraMonoRuntimeInvoke == null)
            {
                return false;
            }
            if (!this.TryEnsureGameTeleportMethods())
            {
                return false;
            }
            IntPtr exc = IntPtr.Zero;
            if (hasRot && this.gameTeleportLookAtEditorMethod != IntPtr.Zero)
            {
                Vector3 pos = target;
                Vector3 euler = rot.eulerAngles;
                IntPtr* args = stackalloc IntPtr[2];
                args[0] = (IntPtr)(&pos);
                args[1] = (IntPtr)(&euler);
                auraMonoRuntimeInvoke(this.gameTeleportLookAtEditorMethod, IntPtr.Zero, (IntPtr)args, ref exc);
                return exc == IntPtr.Zero;
            }
            else
            {
                Vector3 pos = target;
                IntPtr* args = stackalloc IntPtr[1];
                args[0] = (IntPtr)(&pos);
                auraMonoRuntimeInvoke(this.gameTeleportAutoMoveMethod, IntPtr.Zero, (IntPtr)args, ref exc);
                return exc == IntPtr.Zero;
            }
        }

        // Token: 0x06000025 RID: 37 RVA: 0x00006E00 File Offset: 0x00005000
        private void TeleportToLocation(Vector3 targetPos)
        {
            Breadcrumbs.Drop("Teleport", targetPos.ToString("F1"));
            if (this.IsPlayerDrivingVehicle())
            {
                if (this.TryTeleportVehicleToLocation(targetPos, null))
                {
                    return;
                }

                ModLogger.Msg("[VehicleTeleport] vehicle warp unavailable");
                return;
            }

            bool warped = this.TryGameTeleportAuraMono(targetPos, false, Quaternion.identity);
            GameObject gameObject = GameObject.Find("p_player_skeleton(Clone)");
            bool flag = gameObject == null;
            if (flag)
            {
                if (!warped)
                {
                    ModLogger.Msg("Player not found!");
                }
            }
            else
            {
                this.teleportSyncPosition = targetPos;
                this.noclipFootHoldValid = false; // noclip hover re-seeds at the warp target
                CharacterController component = gameObject.GetComponent<CharacterController>();
                bool flag2 = component != null;
                if (flag2)
                {
                    component.enabled = false;
                }
                gameObject.transform.position = targetPos;
                bool flag3 = component != null;
                if (flag3)
                {
                    component.enabled = true;
                }
                this.teleportFramesRemaining = 30;
            }
        }

        private void TeleportToLocation(Vector3 targetPos, Quaternion targetRot)
        {
            if (this.IsPlayerDrivingVehicle())
            {
                if (this.TryTeleportVehicleToLocation(targetPos, targetRot))
                {
                    return;
                }

                ModLogger.Msg("[VehicleTeleport] vehicle warp unavailable");
                return;
            }

            bool warped = this.TryGameTeleportAuraMono(targetPos, true, targetRot);
            GameObject gameObject = GameObject.Find("p_player_skeleton(Clone)");
            bool flag = gameObject == null;
            if (flag)
            {
                if (!warped)
                {
                    ModLogger.Msg("Player not found!");
                }
            }
            else
            {
                this.teleportSyncPosition = targetPos;
                this.teleportSyncRotation = targetRot;
                this.noclipFootHoldValid = false; // noclip hover re-seeds at the warp target
                CharacterController component = gameObject.GetComponent<CharacterController>();
                bool flag2 = component != null;
                if (flag2)
                {
                    component.enabled = false;
                }
                gameObject.transform.position = targetPos;
                gameObject.transform.rotation = targetRot;
                bool flag3 = component != null;
                if (flag3)
                {
                    component.enabled = true;
                }
                this.teleportFramesRemaining = 30;
                this.playerRotationFramesRemaining = 30;
            }
        }

        private void TeleportTo(Vector3 targetPos)
        {
            this.TryGameTeleportAuraMono(targetPos, false, Quaternion.identity);
            this.teleportSyncPosition = targetPos;
            this.noclipFootHoldValid = false; // noclip hover re-seeds at the warp target
            teleportFramesRemaining = 10;
            GameObject p = GetPlayer();
            if (p != null)
            {
                p.transform.position = targetPos;
                if (p.transform.root != null) p.transform.root.position = targetPos;
            }
        }

        // Short post-warp settle nudge: plain transform writes for a few frames (NOT a patch).
        // The game warp (TryGameTeleportAuraMono) is the primary teleport; this only smooths the
        // landing while streaming/animation settles.
        private void SyncTeleportPosition()
        {
            if (teleportFramesRemaining > 0)
            {
                teleportFramesRemaining--;
                GameObject p = GetPlayer();
                if (p != null)
                {
                    p.transform.position = this.teleportSyncPosition;
                    if (p.transform.root != null) p.transform.root.position = this.teleportSyncPosition;
                }
            }
        }

        private string GetCustomTeleportPath()
        {
            return HelperPaths.GetFile("custom_teleports.json");
        }

        private void SaveCustomTeleports()
        {
            try
            {
                UnifiedConfigData config = this.LoadOrCreateUnifiedConfig();
                this.PopulateAllConfigSections(config);
                this.SaveUnifiedConfig(config);
                ModLogger.Msg("Custom Teleports Saved!");
            }
            catch (Exception ex)
            {
                ModLogger.Msg("Error Saving Teleports: " + ex.Message);
            }
        }

        private void LoadCustomTeleports()
        {
            try
            {
                UnifiedConfigData config = this.LoadUnifiedConfig();
                if (config != null)
                {
                    this.customTeleportList.Clear();
                    foreach (CustomTeleportEntry entry in config.CustomTeleports)
                    {
                        if (entry != null) this.customTeleportList.Add(entry);
                    }
                    FishingRouteFeature.ImportCustomSpots(config.FishingRouteSpots);
                    ModLogger.Msg($"Loaded {this.customTeleportList.Count} custom teleports.");
                    return;
                }
                string path = this.GetCustomTeleportPath();
                if (File.Exists(path))
                {
                    this.customTeleportList.Clear();
                    string[] lines = File.ReadAllLines(path);
                    foreach (string line in lines)
                    {
                        if (line.Contains("\"name\":"))
                        {
                            try 
                            {
                                // Simple efficient parsing for flat structure
                                string name = GetJsonString(line, "\"name\":");
                                float x = GetJsonFloat(line, "\"x\":");
                                float y = GetJsonFloat(line, "\"y\":");
                                float z = GetJsonFloat(line, "\"z\":");
                                
                                this.customTeleportList.Add(new CustomTeleportEntry { name = name, position = new Vector3(x, y, z) });
                            } 
                            catch {}
                        }
                    }
                    ModLogger.Msg($"Loaded {this.customTeleportList.Count} custom teleports.");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Msg("Error Loading Teleports: " + ex.Message);
            }
        }

        [Serializable]
        public class CustomTeleportEntry
        {
            public string name;
            public Vector3 position;
        }

    }
}
