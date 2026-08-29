using System;
using System.Collections.Generic;
using UnityEngine;

namespace HeartopiaMod
{
    // ============================================================================================
    // WORLD OBJECT CACHE — one shared way to ask "every live component of type T", with no Refresh
    // button anywhere.
    //
    // ── THE FINDING THAT SHAPES THIS ────────────────────────────────────────────────────────────
    // The cache already exists, inside the game. EntityWorld keeps
    //
    //     _allSystems : Dictionary<Type, ComponentSystem>
    //       └─ ComponentSystem._components : Dictionary<uint netId, EntityComponent>
    //
    // and the game maintains it on every add and remove. Entities.GetComponents<T>() does not scan
    // the world: it COPIES that dictionary into a fresh List. So a cache in the mod would be a
    // third copy of a registry that is already live, already indexed and already correct, with all
    // the drift risk and none of the benefit.
    //
    // This class therefore stores no component data. It resolves the game's ComponentSystem for a
    // type once, holds that pointer, and reads through it.
    //
    // ── WHY GetComponentSystem(Type) AND NOT GetComponents<T>() ─────────────────────────────────
    // The generic overload has to be inflated and compiled per type through AuraMono, which is the
    // expensive and crash-prone half of the current path. GetComponentSystem has a NON-GENERIC
    // overload taking a System.Type (verified live: arity 1), so the type is built once as a
    // managed object and the call needs no inflate at all.
    //
    // ── EVENTS ARE EDGES, NOT TRANSPORT ─────────────────────────────────────────────────────────
    // Two hooks cover the whole lifecycle, out of ~13 free slots:
    //   G2UEntitySpawnedEvent   spawn AND unspawn, via its `active` field
    //   LevelObjectReady        create AND destroy, via its `ready` field
    // Handlers set a dirty flag and nothing else. EntityCreateEvent was measured at ~1650/s during
    // a world load, so any real work inside a handler is fatal; and since the STORE is the game's
    // own dictionary, there is nothing for a handler to copy anyway. The flag exists only to tell
    // readers "look again", never to carry data.
    //
    // ── EPOCH, NOT TTL ──────────────────────────────────────────────────────────────────────────
    // Every other cache in this mod is TTL-only and blind to a world change, which is a latent bug:
    // a stale entry from the previous town looks fresh for its whole TTL. The resolved
    // ComponentSystem pointers are dropped on auraMonoWorldEpoch change, which is the same
    // discipline AuraMonoObjectCache already applies to service singletons.
    // ============================================================================================
    public partial class HeartopiaComplete
    {
        private sealed class WorldObjectSystemHandle
        {
            public IntPtr SystemObj = IntPtr.Zero;      // ComponentSystem instance, pinned
            public uint Pin;
            public int Epoch = -1;
            public IntPtr GetReadOnlyMethod = IntPtr.Zero;
            public IntPtr GetComponentsMethod = IntPtr.Zero;
            public IntPtr GetComponentMethod = IntPtr.Zero;
        }

        private readonly Dictionary<string, WorldObjectSystemHandle> worldObjectSystems =
            new Dictionary<string, WorldObjectSystemHandle>(StringComparer.Ordinal);

        private IntPtr worldObjectEntityWorldClass = IntPtr.Zero;
        private IntPtr worldObjectGetComponentSystemMethod = IntPtr.Zero;
        private int worldObjectResolveEpoch = -1;

        // Set by the lifecycle hooks. Readers that keep their own derived state check and clear it;
        // the cache itself needs no flag, since it reads the live dictionary every time.
        private bool worldObjectCacheDirty = true;
        private int worldObjectDirtyCount = 0;

        internal bool IsWorldObjectCacheDirty()
        {
            return this.worldObjectCacheDirty;
        }

        internal void ClearWorldObjectCacheDirty()
        {
            this.worldObjectCacheDirty = false;
        }

        internal string GetWorldObjectCacheStatus()
        {
            return "systems=" + this.worldObjectSystems.Count
                + " edges=" + this.worldObjectDirtyCount
                + (this.worldObjectCacheDirty ? " dirty" : " clean");
        }

        // ---------------------------------------------------------------- lifecycle edges

        // World-ready callback. Returning true retires it for this world; returning false leaves it
        // armed so a hook that could not install yet is retried on the next gate pass.
        private bool OnWorldReadyInstallWorldObjectCache()
        {
            return this.EnsureWorldObjectCacheHooks();
        }

        // Registered once per world, from the world-ready gate. Two hooks, both global, both
        // payload-small.
        internal bool EnsureWorldObjectCacheHooks()
        {
            if (this.worldObjectHooksInstalledEpoch != auraMonoWorldEpoch)
            {
                this.worldObjectHooksInstalled = false;
                this.worldObjectHooksInstalledEpoch = auraMonoWorldEpoch;
            }

            if (this.worldObjectHooksInstalled)
            {
                return true;
            }

            // Payload sizes are the struct layouts: G2UEntitySpawnedEvent is
            // uint entityNetId @0, InstanceID @8, bool active @16, uint parentNetId @20;
            // LevelObjectReady is ulong levelObjectId @0, bool ready @8.
            bool spawned = this.RegisterGameEventHook(
                "XDTDataAndProtocol.Events.G2UEntitySpawnedEvent", 24,
                this.OnWorldObjectEntitySpawnedEdge);

            bool levelObject = this.RegisterGameEventHook(
                "XDTDataAndProtocol.Events.LevelObjectReady", 16,
                this.OnWorldObjectLevelObjectEdge);

            // Partial success is still useful: either edge alone keeps the cache fresher than a
            // timer would, and the periodic sweep covers whichever one is missing.
            this.worldObjectHooksInstalled = spawned || levelObject;
            ModLogger.Msg("[WorldCache] lifecycle hooks: spawned=" + spawned + " levelObject=" + levelObject + ".");
            return this.worldObjectHooksInstalled;
        }

        // Both handlers run inside the dispatch detour. Two field writes and nothing else: no
        // allocation, no mono call, no logging, and no Unity API either — Time.unscaledTime is an
        // interop call, which does not belong on a path that fires ~1650 times a second during a
        // world load. Whoever needs a timestamp reads one on the main thread.
        private void OnWorldObjectEntitySpawnedEdge(GameEventSnapshot snap)
        {
            this.worldObjectCacheDirty = true;
            this.worldObjectDirtyCount++;
        }

        private void OnWorldObjectLevelObjectEdge(GameEventSnapshot snap)
        {
            this.worldObjectCacheDirty = true;
            this.worldObjectDirtyCount++;
        }

        // ---------------------------------------------------------------- resolution

        private unsafe bool EnsureWorldObjectEntityWorldResolved()
        {
            if (this.worldObjectResolveEpoch == auraMonoWorldEpoch
                && this.worldObjectGetComponentSystemMethod != IntPtr.Zero)
            {
                return true;
            }

            // A world change invalidates every resolved pointer, including the per-type systems:
            // EntityWorld.Init rebuilds _allSystems from scratch.
            if (this.worldObjectResolveEpoch != auraMonoWorldEpoch)
            {
                this.DropWorldObjectSystems();
                this.worldObjectResolveEpoch = auraMonoWorldEpoch;
                this.worldObjectEntityWorldClass = IntPtr.Zero;
                this.worldObjectGetComponentSystemMethod = IntPtr.Zero;
            }

            if (!this.EnsureAuraMonoApiReady() || !this.AttachAuraMonoThread())
            {
                return false;
            }

            IntPtr klass = this.FindAuraMonoClassByFullName("XDTLevelAndEntity.Core.World.EntityWorld");
            if (klass == IntPtr.Zero)
            {
                return false;
            }

            // Arity 1 is the non-generic overload taking a System.Type. The arity-0 one is the
            // generic GetComponentSystem<T>, which would need an inflate.
            IntPtr method = this.FindAuraMonoMethodOnHierarchy(klass, "GetComponentSystem", 1);
            if (method == IntPtr.Zero)
            {
                return false;
            }

            this.worldObjectEntityWorldClass = klass;
            this.worldObjectGetComponentSystemMethod = method;
            return true;
        }

        private void DropWorldObjectSystems()
        {
            foreach (KeyValuePair<string, WorldObjectSystemHandle> kv in this.worldObjectSystems)
            {
                WorldObjectSystemHandle handle = kv.Value;
                if (handle != null && handle.Pin != 0U)
                {
                    AuraMonoPinFree(handle.Pin);
                    handle.Pin = 0U;
                    handle.SystemObj = IntPtr.Zero;
                }
            }

            this.worldObjectSystems.Clear();
        }

        // The ComponentSystem for one component type, resolved once and pinned. assemblyQualified
        // is e.g. "XDTLevelAndEntity.Gameplay.Component.Homeland.CookBuildComponent, XDTLevelAndEntity".
        private unsafe WorldObjectSystemHandle ResolveWorldObjectSystem(string assemblyQualifiedName)
        {
            if (string.IsNullOrWhiteSpace(assemblyQualifiedName) || !this.EnsureWorldObjectEntityWorldResolved())
            {
                return null;
            }

            if (this.worldObjectSystems.TryGetValue(assemblyQualifiedName, out WorldObjectSystemHandle cached)
                && cached != null && cached.Epoch == auraMonoWorldEpoch && cached.SystemObj != IntPtr.Zero)
            {
                // The pin can still have been collected if the world changed without the epoch
                // moving; verify rather than trust.
                IntPtr live = AuraMonoPinTarget(cached.Pin);
                if (live != IntPtr.Zero)
                {
                    return cached;
                }
            }

            try
            {
                // Type object via Type.GetType(assemblyQualifiedName) — the route proven on this
                // build. mono_class_bind_generic_parameters crashes here and is not used.
                if (auraMonoStringNew == null || auraMonoRuntimeInvoke == null
                    || this.auraMonoTypeGetTypeMethodPtr == IntPtr.Zero)
                {
                    return null;
                }

                IntPtr nameStr = auraMonoStringNew(this.auraMonoRootDomain, assemblyQualifiedName);
                if (nameStr == IntPtr.Zero)
                {
                    return null;
                }

                IntPtr exc = IntPtr.Zero;
                IntPtr* args = stackalloc IntPtr[1];
                args[0] = nameStr;
                IntPtr typeObj = auraMonoRuntimeInvoke(this.auraMonoTypeGetTypeMethodPtr, IntPtr.Zero, (IntPtr)args, ref exc);
                if (exc != IntPtr.Zero || typeObj == IntPtr.Zero)
                {
                    return null;
                }

                exc = IntPtr.Zero;
                args[0] = typeObj;
                IntPtr systemObj = auraMonoRuntimeInvoke(
                    this.worldObjectGetComponentSystemMethod, IntPtr.Zero, (IntPtr)args, ref exc);
                if (exc != IntPtr.Zero || systemObj == IntPtr.Zero)
                {
                    return null;
                }

                uint pin = AuraMonoPinNew(systemObj);
                if (pin == 0U)
                {
                    // Fail closed rather than hold a pointer the moving GC can relocate.
                    return null;
                }

                IntPtr systemClass = auraMonoObjectGetClass != null ? auraMonoObjectGetClass(systemObj) : IntPtr.Zero;
                WorldObjectSystemHandle handle = new WorldObjectSystemHandle
                {
                    SystemObj = systemObj,
                    Pin = pin,
                    Epoch = auraMonoWorldEpoch,
                };

                if (systemClass != IntPtr.Zero)
                {
                    handle.GetReadOnlyMethod = this.FindAuraMonoMethodOnHierarchy(systemClass, "GetReadOnlyComponents", 0);
                    handle.GetComponentsMethod = this.FindAuraMonoMethodOnHierarchy(systemClass, "GetComponents", 1);
                    handle.GetComponentMethod = this.FindAuraMonoMethodOnHierarchy(systemClass, "GetComponent", 1);
                }

                if (this.worldObjectSystems.TryGetValue(assemblyQualifiedName, out WorldObjectSystemHandle old)
                    && old != null && old.Pin != 0U)
                {
                    AuraMonoPinFree(old.Pin);
                }

                this.worldObjectSystems[assemblyQualifiedName] = handle;
                return handle;
            }
            catch (Exception ex)
            {
                ModLogger.Warning("[WorldCache] resolve failed for " + assemblyQualifiedName + ": " + ex.Message);
                return null;
            }
        }

        // ---------------------------------------------------------------- reads

        // Every live component of a type, pinned for the caller. Ownership matches the rest of the
        // AuraMono surface: free the pins when done, and do not keep the pointers.
        //
        // Returns false when the type has no system yet, which is normal before the first instance
        // of that component exists in the world.
        internal unsafe bool TryGetWorldObjects(
            string assemblyQualifiedName, List<IntPtr> results, List<uint> pins)
        {
            if (results == null || pins == null)
            {
                return false;
            }

            results.Clear();
            pins.Clear();

            WorldObjectSystemHandle handle = this.ResolveWorldObjectSystem(assemblyQualifiedName);
            if (handle == null || handle.SystemObj == IntPtr.Zero || auraMonoRuntimeInvoke == null)
            {
                return false;
            }

            try
            {
                // GetReadOnlyComponents() hands back the dictionary's value collection without
                // building a List; GetComponents(list) is the fallback for systems that only
                // expose the copying overload.
                IntPtr collection = IntPtr.Zero;
                if (handle.GetReadOnlyMethod != IntPtr.Zero)
                {
                    IntPtr exc = IntPtr.Zero;
                    collection = auraMonoRuntimeInvoke(handle.GetReadOnlyMethod, handle.SystemObj, IntPtr.Zero, ref exc);
                    if (exc != IntPtr.Zero)
                    {
                        collection = IntPtr.Zero;
                    }
                }

                if (collection == IntPtr.Zero)
                {
                    return false;
                }

                return this.TryEnumerateAuraMonoCollectionItems(collection, results, pins);
            }
            catch (Exception ex)
            {
                ModLogger.Warning("[WorldCache] read failed for " + assemblyQualifiedName + ": " + ex.Message);
                FreeAuraMonoPins(pins);
                results.Clear();
                pins.Clear();
                return false;
            }
        }

        // O(1) lookup by netId, which the dictionary gives for free and which every current
        // consumer emulates with a linear scan.
        internal unsafe bool TryGetWorldObject(string assemblyQualifiedName, uint netId, out IntPtr componentObj)
        {
            componentObj = IntPtr.Zero;
            if (netId == 0U)
            {
                return false;
            }

            WorldObjectSystemHandle handle = this.ResolveWorldObjectSystem(assemblyQualifiedName);
            if (handle == null || handle.GetComponentMethod == IntPtr.Zero || auraMonoRuntimeInvoke == null)
            {
                return false;
            }

            try
            {
                uint id = netId;
                IntPtr exc = IntPtr.Zero;
                IntPtr* args = stackalloc IntPtr[1];
                args[0] = (IntPtr)(&id);
                IntPtr result = auraMonoRuntimeInvoke(handle.GetComponentMethod, handle.SystemObj, (IntPtr)args, ref exc);
                if (exc != IntPtr.Zero || result == IntPtr.Zero)
                {
                    return false;
                }

                componentObj = result;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
