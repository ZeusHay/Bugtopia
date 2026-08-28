using System;
using UnityEngine;

namespace HeartopiaMod
{
    // ============================================================================================
    // FARM TOWN HOP — when the town runs dry, get a different town instead of pacing an empty one.
    //
    // THE PROBLEM. Resource nodes go on a respawn cooldown after being collected. The farm already
    // knows this — RefreshCollectableScan reads the cooldown off the component and
    // FindClosestAvailableNode skips cold nodes — so once a town is drained the farm does not stall
    // on a dead node; it cycles to the next area waypoint. What it cannot do is notice that EVERY
    // waypoint came up empty, because each cycle only ever knows about itself. The farm then walks
    // the whole rotation indefinitely, collecting nothing, waiting for respawns.
    //
    // THE SIGNAL. Farm.cs raises "No nodes found, cycling..." exactly when a scan found no
    // available node for 5 s and the farm gives up on the current spot. Counting those in a row,
    // and clearing the count the moment any node IS taken, gives a number that means "consecutive
    // waypoints that had nothing". Cross a threshold and the town — not the spot — is what is
    // empty.
    //
    // THE ACTION. LoginSystem.TeleportToRoom(MasterRoom, ...) is what the game's own UI calls to
    // move between towns (VisitNextWidget takes the identical path for BuildCompetitionView). It
    // is `void`, not `async UniTask`, so it can be invoked directly instead of driving a UniTask
    // state machine through AuraMono; internally it builds an EnterWorldRoomCommand and hands it
    // to TransferProtocolManager. The server picks the instance. Reached through AuraMono because
    // XDTGUI.Module.Login lives in embedded Mono, like the rest of the game's managed code.
    //
    // WHY THE GUARDS ARE NOT OPTIONAL. A town hop is the heaviest thing this mod can ask for: it
    // drops the connection, replays a loading screen and reassigns every netId in the world. Get
    // the "empty" verdict wrong and the farm hops forever, which is worse than farming nothing.
    // So: off by default, a hard cooldown between hops, a session cap, and a hop is refused unless
    // the farm is actually running. The counter is also cleared on every successful collect, which
    // means a single node found anywhere in the rotation is enough to say the town is still alive.
    //
    // NOT PERSISTED beyond the toggle: hop counts and timers are session state by nature.
    // ============================================================================================
    public partial class HeartopiaComplete
    {
        // Consecutive "No nodes found, cycling..." verdicts. Reset by any successful node pick.
        private int farmTownHopEmptyCycles = 0;
        private float farmTownHopLastAttemptAt = -9999f;
        private int farmTownHopsThisSession = 0;
        private string farmTownHopStatus = "Idle.";
        private float farmTownHopArmedAt = -9999f;

        // A hop takes a loading screen; anything shorter than this and a slow town load would be
        // read as a second empty town and hop again mid-load.
        private const float FarmTownHopCooldownSeconds = 90f;

        // Backstop against a misread that would otherwise hop for the whole session. Twenty hops
        // is far past any legitimate farm run and still finite.
        private const int FarmTownHopMaxPerSession = 20;

        // After arriving, the world needs a moment before a verdict about it means anything: the
        // radar has to rebuild its marker list before "no nodes" is a fact rather than a symptom
        // of having just arrived.
        private const float FarmTownHopSettleSeconds = 20f;

        internal string GetFarmTownHopStatus()
        {
            if (!this.farmTownHopEnabled)
            {
                return "Off.";
            }

            return this.farmTownHopStatus
                + " (" + this.farmTownHopEmptyCycles.ToString() + "/"
                + this.farmTownHopEmptyCyclesThreshold.ToString() + " empty"
                + (this.farmTownHopsThisSession > 0
                    ? ", " + this.farmTownHopsThisSession.ToString() + " hop(s) this session"
                    : string.Empty)
                + ")";
        }

        // Any node actually taken proves the town still has something. Called from the farm's
        // node-acquired paths — one live node anywhere clears the whole verdict.
        internal void NoteFarmTownHopNodeFound()
        {
            if (this.farmTownHopEmptyCycles == 0)
            {
                return;
            }

            this.farmTownHopEmptyCycles = 0;
            if (this.farmTownHopEnabled)
            {
                this.farmTownHopStatus = "Town has nodes.";
            }
        }

        // Called where Farm.cs decides "No nodes found, cycling...". Returns true when it also
        // requested a town hop, so the caller can report it in the farm status line.
        internal bool NoteFarmTownHopEmptyCycle()
        {
            this.farmTownHopEmptyCycles++;

            if (!this.farmTownHopEnabled)
            {
                return false;
            }

            if (this.farmTownHopEmptyCycles < this.farmTownHopEmptyCyclesThreshold)
            {
                this.farmTownHopStatus = "Area empty — "
                    + (this.farmTownHopEmptyCyclesThreshold - this.farmTownHopEmptyCycles).ToString()
                    + " more before hopping.";
                return false;
            }

            float now = Time.unscaledTime;

            // The farm must be the thing asking. A hop fired while the farm is stopped would
            // teleport the player out of whatever they were doing by hand.
            if (!this.autoFarmActive)
            {
                this.farmTownHopStatus = "Farm not running — hop skipped.";
                return false;
            }

            if (now - this.farmTownHopArmedAt < FarmTownHopSettleSeconds)
            {
                this.farmTownHopStatus = "Just arrived — letting the town settle.";
                return false;
            }

            if (now - this.farmTownHopLastAttemptAt < FarmTownHopCooldownSeconds)
            {
                this.farmTownHopStatus = "Hop cooldown ("
                    + (FarmTownHopCooldownSeconds - (now - this.farmTownHopLastAttemptAt)).ToString("F0")
                    + "s).";
                return false;
            }

            if (this.farmTownHopsThisSession >= FarmTownHopMaxPerSession)
            {
                this.farmTownHopStatus = "Session hop limit reached (" + FarmTownHopMaxPerSession.ToString() + ").";
                return false;
            }

            this.farmTownHopLastAttemptAt = now;

            if (this.TryHopFarmToNewTown(out string hopStatus))
            {
                this.farmTownHopsThisSession++;
                this.farmTownHopEmptyCycles = 0;
                this.farmTownHopArmedAt = now;
                this.farmTownHopStatus = "Hopping to a new town... (" + this.farmTownHopsThisSession.ToString() + ")";
                this.AddMenuNotification(this.L("Town drained — moving to another town"),
                    new Color(0.55f, 0.88f, 1f));
                ModLogger.Msg("[TownHop] requested a new town after "
                    + this.farmTownHopEmptyCyclesThreshold.ToString() + " empty cycles; hop #"
                    + this.farmTownHopsThisSession.ToString() + ".");
                return true;
            }

            this.farmTownHopStatus = "Hop failed: " + hopStatus;
            ModLogger.Warning("[TownHop] hop request failed: " + hopStatus);
            return false;
        }

        // The world changed under us (a hop landing, or any other town change). Re-arm the settle
        // window so the fresh town is not judged before its radar list exists.
        internal void NoteFarmTownHopWorldChanged()
        {
            this.farmTownHopEmptyCycles = 0;
            this.farmTownHopArmedAt = Time.unscaledTime;
            if (this.farmTownHopEnabled)
            {
                this.farmTownHopStatus = "New town — settling.";
            }
        }

        // LoginSystem.TeleportToRoom(roomType, withReason, withPlayers, enterParam, teleportId,
        //                            enterFrom, fromParam, wantConvertTip)
        //
        // Reference-typed arguments are passed as null (IntPtr.Zero) rather than as fresh Mono
        // strings. That is safe for THIS call and not in general: the private overload the wrapper
        // forwards to only reads FromParam inside `case EnterWorldRoomFrom.FriendHoldHands`, and
        // it guards that read with string.IsNullOrEmpty. With enterFrom = None the branch is not
        // taken and no string is ever dereferenced. Sending a From that does read them would need
        // real strings built through NewAuraMonoStringUtf8.
        private unsafe bool TryHopFarmToNewTown(out string status)
        {
            status = string.Empty;

            try
            {
                if (!this.TryResolveAuraMonoModule("XDTGUI.Module.Login.LoginSystem", out IntPtr loginSystemObj)
                    || loginSystemObj == IntPtr.Zero
                    || auraMonoObjectGetClass == null
                    || auraMonoRuntimeInvoke == null)
                {
                    status = "LoginSystem unavailable.";
                    return false;
                }

                IntPtr loginSystemClass = auraMonoObjectGetClass(loginSystemObj);
                if (loginSystemClass == IntPtr.Zero)
                {
                    status = "LoginSystem class unavailable.";
                    return false;
                }

                // Arity 8 picks the public wrapper, not the private static overload that takes a
                // prebuilt EnterWorldRoomCommand — building that struct through AuraMono would mean
                // boxing and pinning a value type for no gain.
                IntPtr teleportMethod = this.FindAuraMonoMethodOnHierarchy(loginSystemClass, "TeleportToRoom", 8);
                if (teleportMethod == IntPtr.Zero)
                {
                    status = "TeleportToRoom(8) not found.";
                    return false;
                }

                int roomType = FarmTownHopMasterRoomType;
                int withReason = 0;      // EEnterWorldWithReason.None
                int teleportId = 0;
                int enterFrom = 0;       // EnterWorldRoomFrom.None
                bool wantConvertTip = false;

                IntPtr exc = IntPtr.Zero;
                IntPtr* args = stackalloc IntPtr[8];
                args[0] = (IntPtr)(&roomType);
                args[1] = (IntPtr)(&withReason);
                args[2] = IntPtr.Zero;   // List<long> withPlayers — null
                args[3] = IntPtr.Zero;   // string enterParam — null, never read (see note above)
                args[4] = (IntPtr)(&teleportId);
                args[5] = (IntPtr)(&enterFrom);
                args[6] = IntPtr.Zero;   // string fromParam — null, never read
                args[7] = (IntPtr)(&wantConvertTip);

                auraMonoRuntimeInvoke(teleportMethod, loginSystemObj, (IntPtr)args, ref exc);
                if (exc != IntPtr.Zero)
                {
                    status = "TeleportToRoom raised an exception.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                status = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        // ERelateRoomType.MasterRoom — the public town (RoomLevelId.StarTown). First member of the
        // enum, so 0; kept named rather than inline so the intent survives an enum reorder being
        // noticed, instead of silently sending players to a blueprint room.
        private const int FarmTownHopMasterRoomType = 0;
    }
}
