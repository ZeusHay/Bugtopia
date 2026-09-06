using System;

namespace HeartopiaMod
{
    // ============================================================================================
    // BACKPACK CHANGE SEQUENCE — the inventory half of the cache system.
    //
    // WHY THIS IS NOT THE WORLD OBJECT CACHE. WorldObjectCacheFeature reads EntityWorld's per-type
    // ComponentSystem, which only holds EntityComponent instances. A backpack stack is not one: it
    // is a struct in BackPackSystem's own storage, so there is no ComponentSystem to read and
    // GetComponentSystem would just build an empty UtilComponentSystem and answer "nothing here"
    // forever. The registry is the wrong shape for this data, and the right primitive is the same
    // one underneath it: the game's own change event.
    //
    // WHAT THIS STORES. Nothing. No item data, no snapshot. Only a counter per storage, bumped when
    // the game says that storage changed. Consumers keep the sequence value their last scan was
    // built from and rescan when it moves, which is the same watermark discipline the world cache
    // uses for spawn/despawn edges.
    //
    // WHY PER STORAGE AND NOT ONE COUNTER. RefreshBackPackEvent carries an EStorageType
    // (Common=0, Backpack=1, Warehouse=2, Garage=3, Avatar=4, KittyWardrobe=5, Pendant=6,
    // Hidden=7, Error=8) and the game raises it for every one of them. A full backpack scan costs
    // ~49 ms, so a garage mutation must not be able to force one.
    //
    // WHY THE TTL FALLBACK STAYS IN THE CONSUMERS. Registering a hook is metadata; the native
    // detour behind it can still fail to install or be installed later, and a consumer that trusted
    // a sequence which never moves would freeze on its first result. IsBackpackChangeHookLive is
    // what tells a consumer it is allowed to drop its clock.
    // ============================================================================================
    public partial class HeartopiaComplete
    {
        private const string BackpackChangeEventName = "XDTDataAndProtocol.Events.RefreshBackPackEvent";
        private const int BackpackChangeEventBytes = 4;   // struct RefreshBackPackEvent { EStorageType storageType; }
        private const int BackpackStorageTypeCount = 9;   // EStorageType.Common .. EStorageType.Error

        internal const int BackpackStorageBackpack = 1;
        internal const int BackpackStorageWarehouse = 2;
        internal const int BackpackStorageAny = -1;

        private readonly long[] backpackChangeSeqByStorage = new long[BackpackStorageTypeCount];

        // Starts at 1 so a consumer initialised to -1 (or 0) always reads as stale on its first look.
        private long backpackChangeSeqAny = 1L;
        private int backpackCacheEpoch = -1;
        private bool backpackChangeHookInstalled;

        // World-ready callback. Registered once and kept, because the detour outlives a world.
        private bool OnWorldReadyInstallBackpackChangeHook()
        {
            return this.EnsureBackpackChangeHook();
        }

        // ONCE PER PROCESS. RegisterGameEventHook adds to the handler list of a name it already
        // knows, so an epoch-keyed reset would stack a duplicate handler on every world change and
        // free none of them. The detour survives the world; the registration must not be repeated.
        internal bool EnsureBackpackChangeHook()
        {
            if (this.backpackChangeHookInstalled)
            {
                return true;
            }

            this.backpackChangeHookInstalled = true;
            return this.RegisterGameEventHook(
                BackpackChangeEventName, BackpackChangeEventBytes, this.OnBackpackChangedEdge);
        }

        // Runs on the event drain. One field read and two increments: no allocation, no Mono call,
        // no Unity API. Whoever needs a timestamp reads one on the main thread.
        private void OnBackpackChangedEdge(GameEventSnapshot e)
        {
            int storage = e.ReadInt32(0);
            if ((uint)storage < (uint)BackpackStorageTypeCount)
            {
                this.backpackChangeSeqByStorage[storage]++;
            }

            this.backpackChangeSeqAny++;
        }

        // The sequence a consumer compares against. A world change invalidates every snapshot built
        // from the old one, so the epoch bumps all of them at once rather than relying on the game
        // to raise an event for a storage the new world simply replaced.
        internal long GetBackpackChangeSeq(int storageType)
        {
            if (this.backpackCacheEpoch != AuraMonoWorldEpoch)
            {
                this.backpackCacheEpoch = AuraMonoWorldEpoch;
                for (int i = 0; i < BackpackStorageTypeCount; i++)
                {
                    this.backpackChangeSeqByStorage[i]++;
                }

                this.backpackChangeSeqAny++;
            }

            if ((uint)storageType < (uint)BackpackStorageTypeCount)
            {
                return this.backpackChangeSeqByStorage[storageType];
            }

            // Anything else, including the "both storages" case, watches the global counter.
            return this.backpackChangeSeqAny;
        }

        // True once the detour is actually in place. Until then the sequence can sit still while the
        // inventory changes, so a consumer must keep its own clock as the floor.
        internal bool IsBackpackChangeHookLive()
        {
            return this.IsGameEventHookInstalled(BackpackChangeEventName);
        }

        internal string GetBackpackCacheStatus()
        {
            return "seq=" + this.backpackChangeSeqAny
                + " bag=" + this.backpackChangeSeqByStorage[BackpackStorageBackpack]
                + " wh=" + this.backpackChangeSeqByStorage[BackpackStorageWarehouse]
                + (this.IsBackpackChangeHookLive() ? " hook=live" : " hook=down");
        }
    }
}
