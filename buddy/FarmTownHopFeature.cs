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
    // THE SIGNAL: A COMPLETED LAP. The farm walks farmLocations in order, wrapping with
    // currentLocationIndex = (currentLocationIndex + 1) % Count. One wrap back past the end means
    // every enabled waypoint in this town has been visited once — and everything collected on the
    // way is now on respawn cooldown. That is the honest definition of "this town is spent", and it
    // is a fact the rotation already knows rather than a guess assembled from timeouts.
    //
    // The first cut of this counted consecutive "No nodes found, cycling..." verdicts instead. That
    // is an approximation of the same idea that can be wrong in both directions: a town with one
    // slow-respawning corner trips it early, and a town where every lap yields a single node never
    // trips it at all.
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
        // Completed laps of the waypoint rotation since arriving in this town.
        private int farmTownHopLaps = 0;

        // Nodes actually taken on the current lap — status text only; a lap is a lap either way.
        private int farmTownHopNodesThisLap = 0;

        // Waypoints committed since the lap started. Answers "how far into the route am I" without
        // duplicating the enable-filter chain that decides which waypoints count.
        private int farmTownHopStopsThisLap = 0;
        private string farmTownHopLastStop = string.Empty;

        // Called for every waypoint the rotation commits to, lap-closing or not.
        internal void NoteFarmTownHopStop(string locationName)
        {
            this.farmTownHopStopsThisLap++;
            this.farmTownHopLastStop = locationName ?? string.Empty;
        }
        private float farmTownHopLastAttemptAt = -9999f;
        private int farmTownHopsThisSession = 0;
        private string farmTownHopStatus = "Idle.";
        private float farmTownHopArmedAt = -9999f;

        // A hop takes a loading screen; anything shorter than this and a slow town load would be
        // read as a second empty town and hop again mid-load.
        private const float FarmTownHopCooldownSeconds = 90f;

        // Backstop against a misread that would otherwise hop forever.
        //
        // ⚠️ THIS WAS 20 AND 20 IS NOT A BACKSTOP, IT IS A CURFEW. "Far past any legitimate farm
        // run" was written thinking of a session measured in minutes. Measured on an overnight run:
        // hop #20 landed a few hours in, and the farm then spent the REST of the night closing 236
        // more routes and walking 129 full rotations without ever leaving the town — the exact
        // "it just stopped changing server" the user woke up to.
        //
        // The real bound on runaway hopping is the 90 s cooldown, which caps this at 40/hour no
        // matter what. This number only has to exceed a long night at that rate.
        private const int FarmTownHopMaxPerSession = 400;

        // After arriving, the world needs a moment before a verdict about it means anything: the
        // radar has to rebuild its marker list before "no nodes" is a fact rather than a symptom
        // of having just arrived.
        private const float FarmTownHopSettleSeconds = 20f;

        // Grace between the lap closing and the hop actually firing. A collect that landed on the
        // last node of the route is still in flight — its loot arrives on a RefreshBackPackEvent
        // that a town change would cut off. Nothing else uses this window; it exists purely so the
        // last pickups of a route are not thrown away by leaving.
        private const float FarmTownHopPendingLootSeconds = 3f;

        // When the lap threshold was reached and the hop is only waiting out the loot grace.
        private float farmTownHopPendingSince = -1f;

        internal string GetFarmTownHopStatus()
        {
            if (!this.farmTownHopEnabled)
            {
                return "Off.";
            }

            return this.farmTownHopStatus
                + " (" + this.farmTownHopLaps.ToString() + "/"
                + this.farmTownHopLapsThreshold.ToString() + " lap(s), stop "
                + this.farmTownHopStopsThisLap.ToString()
                + (string.IsNullOrEmpty(this.farmTownHopLastStop)
                    ? string.Empty
                    : " @ " + this.farmTownHopLastStop)
                + (this.farmTownHopsThisSession > 0
                    ? ", " + this.farmTownHopsThisSession.ToString() + " hop(s) this session"
                    : string.Empty)
                + ")";
        }

        // A fresh run measures a fresh rotation: laps counted before the last Stop describe a tour
        // that is no longer being walked.
        internal void ResetFarmTownHopLapCount()
        {
            this.farmTownHopLaps = 0;
            this.farmTownHopNodesThisLap = 0;
            this.farmTownHopStopsThisLap = 0;
            this.farmTownHopPendingSince = -1f;
        }

        // Drives the armed hop to completion. The lap signal only fires when the rotation wraps,
        // which may not happen again for a whole tour, so the grace window cannot be driven from
        // there — it needs a tick of its own.
        internal void ProcessFarmTownHopPending()
        {
            if (!this.farmTownHopEnabled || this.farmTownHopPendingSince < 0f)
            {
                return;
            }

            if (Time.unscaledTime - this.farmTownHopPendingSince < FarmTownHopPendingLootSeconds)
            {
                return;
            }

            this.TryFireFarmTownHop();
        }

        // Bookkeeping only: which nodes a lap yielded does not change whether the lap happened.
        internal void NoteFarmTownHopNodeFound()
        {
            this.farmTownHopNodesThisLap++;
        }

        // Called from Farm.cs when the waypoint rotation wraps past its end. Returns true when it
        // also requested a town hop, so the caller can report it in the farm status line.
        internal bool NoteFarmTownHopLapCompleted()
        {
            this.farmTownHopLaps++;
            int nodes = this.farmTownHopNodesThisLap;
            int stops = this.farmTownHopStopsThisLap;
            this.farmTownHopNodesThisLap = 0;
            this.farmTownHopStopsThisLap = 0;

            ModLogger.Msg("[TownHop] lap " + this.farmTownHopLaps + "/" + this.farmTownHopLapsThreshold
                + " completed over " + stops + " stop(s) with " + nodes + " node(s); enabled=" + this.farmTownHopEnabled
                + " farmActive=" + this.autoFarmActive + ".");

            if (!this.farmTownHopEnabled)
            {
                return false;
            }

            if (this.farmTownHopLaps < this.farmTownHopLapsThreshold)
            {
                this.farmTownHopStatus = "Lap " + this.farmTownHopLaps.ToString()
                    + " done (" + nodes.ToString() + " node(s)) — "
                    + (this.farmTownHopLapsThreshold - this.farmTownHopLaps).ToString()
                    + " more before hopping.";
                return false;
            }

            // ARM ONLY. The lap signal fires once per rotation wrap, so it cannot also be what
            // waits out the loot grace — the next wrap could be a whole tour away.
            // ProcessFarmTownHopPending pulls the trigger.
            this.farmTownHopPendingSince = Time.unscaledTime;
            this.farmTownHopStatus = "Route done (" + nodes.ToString() + " node(s)) — collecting the last drops...";
            return false;
        }

        // The armed hop, once the loot grace has elapsed.
        private bool TryFireFarmTownHop()
        {
            float now = Time.unscaledTime;
            this.farmTownHopPendingSince = -1f;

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
                this.farmTownHopLaps = 0;
                this.farmTownHopArmedAt = now;
                this.farmTownHopStatus = "Hopping to a new town... (" + this.farmTownHopsThisSession.ToString() + ")";
                this.AddMenuNotification(this.L("Route finished — moving to another town"),
                    new Color(0.55f, 0.88f, 1f));
                ModLogger.Msg("[TownHop] requested a new town after "
                    + this.farmTownHopLapsThreshold.ToString() + " completed lap(s); hop #"
                    + this.farmTownHopsThisSession.ToString() + ".");
                return true;
            }

            this.farmTownHopStatus = "Hop failed: " + hopStatus;
            ModLogger.Warning("[TownHop] hop request failed: " + hopStatus);
            return false;
        }

        // Registered once, from the world-ready warmups. THE EPOCH IS THE WRONG SIGNAL FOR A TOWN
        // CHANGE and this is the measurement that says so: across two confirmed hops the log shows
        // two "gate closed — level transition started" / "world N ready" pairs and NOT ONE
        // "world epoch ->" line, because auraMonoWorldEpoch tracks the active SCENE handle and a
        // town change keeps the same scene (both hops logged levelType 1, scene 1) — only the room
        // instance behind it changes.
        //
        // So everything hung off the epoch silently skipped every hop: the priority cooldown reset
        // below, and the stove-set drop in NetCookAutoScanFeature. The loading-started callback is
        // the signal that actually fires.
        internal void EnsureFarmTownHopWorldHooks()
        {
            if (this.farmTownHopWorldHookInstalled)
            {
                return;
            }

            this.farmTownHopWorldHookInstalled = true;
            this.RegisterWorldLoadingStartedCallback(() =>
            {
                this.NoteFarmTownHopWorldChanged();
                this.NoteNetCookWorldChanged();
            });
        }

        private bool farmTownHopWorldHookInstalled;

        // The world changed under us (a hop landing, or any other town change). Re-arm the settle
        // window so the fresh town is not judged before its radar list exists.
        internal void NoteFarmTownHopWorldChanged()
        {
            this.farmTownHopLaps = 0;
            this.farmTownHopNodesThisLap = 0;
            this.farmTownHopStopsThisLap = 0;
            this.farmTownHopPendingSince = -1f;
            this.farmTownHopArmedAt = Time.unscaledTime;
            // A node that would not pay out here may well pay out in the next town: the failure
            // record describes THIS world, not the node.
            this.ClearFarmDeadNodes();

            // SO DOES THE PRIORITY COOLDOWN TABLE, and this one was actually breaking the loop.
            // A priority area goes on a five-minute cooldown when it is exhausted; that fact is
            // about an area in the world we just LEFT. Carried across the hop it made every area in
            // the fresh town read as already-drained, GetActivePriorityLocation returned null on
            // arrival, and the farm fell through to the ordinary waypoint rotation instead of
            // working the priority list it was configured with. Measured in the 06:2x run: the very
            // first thing world 2 logged was a farmLocations rotation, not a priority stop.
            //
            // Only the run-start path cleared this before, so it survived every town change.
            this.priorityLocationCooldowns.Clear();
            this.currentPriorityLocation = null;
            this.farmPriorityRouteHadWork = false;
            this.farmPriorityLastReportedStop = Vector3.positiveInfinity;
            this.RefreshActivePriorityLocations();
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
