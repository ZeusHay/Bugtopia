using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace HeartopiaMod
{
    // ============================================================================================
    // MASS COOK AUTO SCAN — keep the stove set current without a Capture button.
    //
    // WHY THIS IS NOT "CALL THE CAPTURE ON A TIMER". TryCaptureNetCookFromCurrentTarget opens with
    //
    //     netCookTargets.Clear(); netCookStatusCache.Clear(); netCookStatusByLevelObject.Clear();
    //
    // and NetCookTargetContext carries live per-stove state: Phase, PrepareConfirmed, SentCount,
    // TrustedCollected. Wiping that mid-cook makes the loop re-prepare stoves that are already
    // cooking, and netCookStatusByLevelObject is the only source of remote cooking status: without
    // it the QTE relief goes blind, and relief sent outside the Danger window burns the dish. It
    // also resets the send count and can reselect the recipe. So the timer path is a separate,
    // MERGE-ONLY resolver that never clears anything.
    //
    // COST. Measured in the running game after the registry migration: 2.9 / 1.9 / 1.7 ms for a
    // sweep that finds 24 stoves. The old figure in this comment (1.5-2.5k AuraMono invokes and
    // several hundred pins) was measured on the pre-migration path, which inflated a generic and
    // copied the component dictionary; reading the game's own dictionary costs neither.
    //
    // WHEN IT RUNS. Globally, from OnUpdate, like every other feature. It used to hang off the
    // Mass Cook tab driver on the strength of that stale cost figure, which bought nothing and
    // meant the stove list was empty until you opened the tab and then waited out an interval.
    // Two conditions remain, and neither is about cost: the world must be queryable, and cooking
    // must NOT be active. The second is what keeps the merge away from the state the cook loop is
    // mutating.
    //
    // WHY THERE IS NO EVENT-DRIVEN VERSION. The mod already registers stoves from cooking events,
    // but that only ever sees stoves that are COOKING. An idle stove raises nothing the mod can
    // hook without patching IL2CPP .text, which the project forbids. A periodic scan is the only
    // source for idle stoves.
    //
    // DISCOVERY IS NOT MEMORY. The auto scan feeds the working set only. It deliberately does not
    // write netCookRegisteredTargets: that registry is append-only until Reset Capture, so an
    // automatic writer would turn "Remember Stoves" into "every stove in every town I walked
    // through this session", restored at any distance on the next start.
    // ============================================================================================
    public partial class HeartopiaComplete
    {
        private float nextNetCookAutoScanAt = 0f;
        private float netCookAutoScanFloorUntil = 0f;

        // Silences the three per-scan lines while the AUTOMATIC sweep runs. The sweep is global
        // now and fires every few seconds whether or not anyone is cooking, which put 6009 lines —
        // 18% of an overnight log — into the file for a feature that was not in use. The manual
        // capture path still logs normally: there a human asked, so an answer is wanted.
        private bool netCookQuietScan;

        // World the current target set belongs to. -1 = none held.
        private int netCookTargetsEpoch = -1;
        private int netCookTargetsWorldSeq = -1;

        // Bumped on every level transition, town changes included. See DropNetCookTargetsOnWorldChange.
        private int netCookWorldChangeSeq = 0;

        internal void NoteNetCookWorldChanged()
        {
            this.netCookWorldChangeSeq++;
        }
        private int netCookAutoScanAddedLast = 0;
        private float netCookAutoScanLastAt = 0f;

        // Watermark against WorldObjectCacheFeature.GetWorldObjectEdgeCount(). -1 forces the first
        // sweep: the counter starts at 0, so "never looked" must not compare equal to "no edges".
        private int netCookAutoScanSeenEdgeCount = -1;

        // BACKSTOP, not the cadence. Only reached when the world has raised no edge at all: the
        // world can change in ways the lifecycle events do not report (a stove built by someone
        // else out of streaming range, say), so something has to look eventually.
        private const float NetCookAutoScanIntervalSeconds = 5f;

        // Hard floor an edge may not cross. The sweep measures ~2 ms, so three per second is a
        // rounding error on the frame budget, and it caps the cost during a load when the edge
        // counter moves every single frame.
        private const float NetCookAutoScanEdgeFloorSeconds = 0.35f;

        // Retry cadence while the capture path reports "not ready". This is NOT the scan interval:
        // the readiness gate has its own warm-up windows, and the only job here is to be back the
        // moment they close. It used to be 6 s, which stacked on top of the interval and made the
        // first stove list show up ~10 s late.
        private const float NetCookAutoScanNotReadyRetrySeconds = 0.5f;

        // Driven from the global OnUpdate, next to ProcessNetCookLoop.
        internal void ProcessNetCookAutoScan()
        {
            if (!this.netCookAutoScanEnabled)
            {
                return;
            }

            // Never while the cook loop owns the target list.
            if (this.netCookEnabled || this.netCookCaptureInProgress || this.netCookCaptureCoroutine != null)
            {
                return;
            }

            this.DropNetCookTargetsOnWorldChange();

            // THE EDGE DECIDES, THE CLOCK ONLY BACKSTOPS. This used to read the clock FIRST, which
            // made the interval a gate rather than a ceiling: the world could raise an edge and the
            // sweep still sat out the rest of the 5 s. That is the opposite of the design. The edge
            // now bypasses the interval and is bounded only by a short floor, which is the same
            // shape RefreshCollectableScan uses.
            //
            // A WATERMARK, NOT THE SHARED FLAG. ClearWorldObjectCacheDirty consumes the edge for
            // every reader of the cache, so the next feature onto it would starve this one.
            //
            // AN EMPTY SET ALWAYS RE-ARMS. Reset Capture empties netCookTargets without touching the
            // world, so on the edge gate alone the count stayed at 0 until something spawned: in a
            // static town the stove list never came back. Nothing to cook on is by definition a
            // stale answer.
            float now = Time.unscaledTime;
            int edgeCount = this.GetWorldObjectEdgeCount();
            bool worldChanged = edgeCount != this.netCookAutoScanSeenEdgeCount;
            bool wantScan = worldChanged || this.netCookTargets.Count <= 0 || this.netCookAutoScanLastAt <= 0f;

            if (now < this.netCookAutoScanFloorUntil)
            {
                return;     // inside the floor: not even an edge gets through
            }

            if (!wantScan && now < this.nextNetCookAutoScanAt)
            {
                return;
            }

            if (!this.IsWorldReady || !this.IsNetCookRuntimeCaptureReady(out _))
            {
                // Not ready is not a failure. Come back quickly: the readiness gate has its own
                // warm-up windows and the only job here is to be back the moment they close. The
                // floor is what keeps that retry off the per-frame path.
                this.netCookAutoScanFloorUntil = now + NetCookAutoScanNotReadyRetrySeconds;
                return;
            }

            this.netCookAutoScanFloorUntil = now + NetCookAutoScanEdgeFloorSeconds;
            this.nextNetCookAutoScanAt = now + NetCookAutoScanIntervalSeconds;
            this.RunNetCookAutoScan(edgeCount);
        }

        // A stove set belongs to the world it was found in. netIds are per-world and get recycled,
        // so carrying them across a town change is not merely stale, it is wrong: the old town's 24
        // entries survived alongside the new town's 24 and the panel read 48. Nothing re-streams the
        // old ones, and nothing ever removed them, because the only thing that emptied this list was
        // the Reset Capture button. The epoch is the honest owner of that lifetime.
        //
        // Everything keyed by netId goes together. The status caches especially: a recycled netId
        // pointing at the previous world's cooking state is how the QTE relief ends up firing
        // outside the Danger window and burning a dish.
        private void DropNetCookTargetsOnWorldChange()
        {
            // TWO SIGNALS, because neither covers the other. The epoch catches a real scene change;
            // netCookWorldChangeSeq catches a TOWN change, which keeps the same scene and therefore
            // never moves the epoch — measured across two confirmed town hops, which logged two
            // level transitions and zero epoch lines. Stove netIds are reassigned by both.
            if (this.netCookTargetsEpoch == auraMonoWorldEpoch
                && this.netCookTargetsWorldSeq == this.netCookWorldChangeSeq)
            {
                return;
            }

            this.netCookTargetsEpoch = auraMonoWorldEpoch;
            this.netCookTargetsWorldSeq = this.netCookWorldChangeSeq;

            int dropped = this.netCookTargets.Count;
            this.netCookTargets.Clear();
            this.netCookStatusCache.Clear();
            this.netCookStatusByLevelObject.Clear();
            this.netCookRegisteredTargets.Clear();
            this.netCookRegisteredWorldCookers.Clear();
            this.netCookMaterialNetIds.Clear();
            this.netCookExcludedCookerNetIds.Clear();

            this.netCookCookerNetId = 0U;
            this.netCookCookerStaticId = 0;
            this.netCookCookerType = 0;
            this.netCookLevelObjectNetId = 0UL;
            this.InvalidateNetCookRecipeCache();

            // Force the next tick to sweep rather than wait out the backstop.
            this.netCookAutoScanSeenEdgeCount = -1;
            this.netCookAutoScanLastAt = 0f;

            if (dropped > 0)
            {
                this.NetCookLog("world changed (epoch " + auraMonoWorldEpoch + "): dropped " + dropped + " stove(s) from the previous world.");
            }
        }

        // SYNCHRONOUS, like every other consumer of the registry. This was a coroutine with two
        // yields, and both were justified by the same stale cost figure as the tab gate: the sweep
        // measures ~2 ms, so the frames it handed back bought nothing and only meant the stove list
        // showed up two frames after the world told us it had changed.
        private void RunNetCookAutoScan(int edgeCount)
        {
            List<NetCookTargetContext> discovered = new List<NetCookTargetContext>(64);
            bool ok;
            this.netCookQuietScan = true;
            try
            {
                // registerTargets:false — see the header. Discovery must not write the registry.
                ok = this.TryResolveNetCookContextsFromCookBuildComponents(discovered, false, out _);
            }
            catch (Exception ex)
            {
                this.NetCookLog("auto scan threw: " + ex.Message);
                ok = false;
            }
            finally
            {
                this.netCookQuietScan = false;
            }

            int added = 0;
            if (ok && discovered.Count > 0)
            {
                added = this.MergeNetCookAutoScanTargets(discovered);
            }

            // Advance the watermark only for a sweep that actually ran. One that threw, or that the
            // resolver refused, leaves it where it was so the next tick retries the same edge
            // instead of pretending it was handled.
            if (ok)
            {
                this.netCookAutoScanSeenEdgeCount = edgeCount;
            }

            this.netCookAutoScanAddedLast = added;
            this.netCookAutoScanLastAt = Time.unscaledTime;

            if (added > 0)
            {
                this.NetCookLog("auto scan merged " + added + " new stove(s); set=" + this.netCookTargets.Count + ".");
                // Positions are resolved during the merge, so the markers can refresh from cache.
                this.SyncNetCookCaptureDebugEsp();
            }
        }

        // The captured stove closest to the player, which is the one they are standing at.
        private NetCookTargetContext PickNearestNetCookTarget()
        {
            Vector3 origin;
            if (!this.TryGetNetCookScanOrigin(out origin, out _))
            {
                return null;
            }

            NetCookTargetContext best = null;
            float bestSqr = float.MaxValue;
            for (int i = 0; i < this.netCookTargets.Count; i++)
            {
                NetCookTargetContext candidate = this.netCookTargets[i];
                if (candidate == null || !candidate.HasWorldPosition)
                {
                    continue;
                }

                float sqr = (candidate.WorldPosition - origin).sqrMagnitude;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    best = candidate;
                }
            }

            return best;
        }

        // Drops stoves that cannot cook what the adopted cooker cooks. Only ever runs right after
        // an identity is adopted, and never while the cook loop owns the list.
        private void RemoveNetCookTargetsOfOtherKinds()
        {
            if (this.netCookCookerStaticId <= 0)
            {
                return;
            }

            int removed = 0;
            for (int i = this.netCookTargets.Count - 1; i >= 0; i--)
            {
                NetCookTargetContext candidate = this.netCookTargets[i];
                if (candidate != null && candidate.CookerStaticId > 0
                    && candidate.CookerStaticId != this.netCookCookerStaticId)
                {
                    this.netCookTargets.RemoveAt(i);
                    removed++;
                }
            }

            if (removed > 0)
            {
                this.NetCookLog("dropped " + removed + " stove(s) of a different kind; set=" + this.netCookTargets.Count + ".");
            }
        }

        // Adds only stoves the working set does not have. Never clears, never reorders anything the
        // cook loop depends on, never touches status caches.
        private int MergeNetCookAutoScanTargets(List<NetCookTargetContext> discovered)
        {
            HashSet<string> present = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < this.netCookTargets.Count; i++)
            {
                NetCookTargetContext existing = this.netCookTargets[i];
                if (existing != null)
                {
                    present.Add(existing.CookerNetId + ":" + existing.LevelObjectNetId);
                }
            }

            // Capture Own is a user setting about WHOSE stoves may be used; an automatic scan that
            // ignored it would quietly cook on a neighbour's stoves, which is exactly what that
            // toggle exists to prevent.
            string ownStatus = string.Empty;
            if (this.netCookCaptureOwnOnly && !this.ApplyNetCookCaptureOwnFilter(discovered, ref ownStatus))
            {
                return 0;
            }

            // Two stoves can share a level object; the repo has a dedicated pass for that and the
            // pair key alone does not catch it.
            this.RemoveNetCookDuplicateLevelObjectTargets(discovered);

            int added = 0;
            for (int i = 0; i < discovered.Count; i++)
            {
                NetCookTargetContext candidate = discovered[i];
                if (candidate == null || candidate.CookerNetId == 0U || candidate.LevelObjectNetId == 0UL)
                {
                    continue;
                }

                // A stove of a different KIND cannot cook the selected recipe, and letting it in
                // makes the working set inconsistent with the recipe list.
                //
                // The test used to be on CookerType, which reads 0 for every cooker on this build
                // (see the "cookerType=0" in every Registered world cooker line), so it rejected
                // nothing at all. CookerStaticId is the field that actually distinguishes them:
                // 370001 is the ordinary stove, 370024 the onsen egg cooker with its single recipe.
                if (this.netCookCookerStaticId > 0 && candidate.CookerStaticId > 0
                    && candidate.CookerStaticId != this.netCookCookerStaticId)
                {
                    continue;
                }

                if (this.netCookCookerType > 0 && candidate.CookerType > 0
                    && candidate.CookerType != this.netCookCookerType)
                {
                    continue;
                }

                if (!present.Add(candidate.CookerNetId + ":" + candidate.LevelObjectNetId))
                {
                    continue;
                }

                if (this.netCookTargets.Count >= this.GetEffectiveNetCookStoveLimit())
                {
                    break;
                }

                this.netCookTargets.Add(candidate);
                added++;
            }

            // First stoves ever seen: adopt the cooker identity so the recipe list can build.
            //
            // THE NEAREST ONE, NOT THE FIRST. This took netCookTargets[0] — whichever the ECS
            // enumeration happened to yield first. That was harmless while the only source was the
            // Capture button, which scanned around the player, so [0] WAS the stove being stood at.
            // The automatic sweep is global, so [0] became arbitrary: measured in-game, a set of 45
            // stoves that was overwhelmingly staticId 370001 adopted a 370024 onsen egg cooker and
            // the recipe list collapsed to its single recipe, leaving the panel on "None" in front
            // of a perfectly ordinary stove.
            if (added > 0 && this.netCookCookerStaticId <= 0 && this.netCookTargets.Count > 0)
            {
                NetCookTargetContext primary = this.PickNearestNetCookTarget() ?? this.netCookTargets[0];
                this.netCookCookerNetId = primary.CookerNetId;
                this.netCookCookerStaticId = primary.CookerStaticId;
                this.netCookCookerType = primary.CookerType;
                this.netCookLevelObjectNetId = primary.LevelObjectNetId;
                this.InvalidateNetCookRecipeCache();
                this.NetCookLog("adopted cooker staticId=" + primary.CookerStaticId
                    + " type=" + primary.CookerType + " from the nearest of " + this.netCookTargets.Count + " stove(s).");

                // The set was gathered before an identity existed, so it can hold other kinds.
                this.RemoveNetCookTargetsOfOtherKinds();
            }

            return added;
        }
    }
}
