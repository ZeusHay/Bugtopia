using System;
using System.Collections;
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
    // COST. One full scan walks every cook-build component in range: measured on a 226-stove
    // homeland it is roughly 1.5-2.5k AuraMono invokes and several hundred pinned handles, all in
    // one frame on the synchronous path. The repo already calibrates work of that shape: BirdFarm
    // forces a >= 9 s interval past ~300 entities, and the Mass Cook broad refresh uses 15 s.
    // Hence a default interval in that range, and a coroutine that yields, rather than a
    // per-frame poll.
    //
    // WHEN IT RUNS. Only with the Mass Cook tab visible (nobody needs a stove scan while looking
    // at another tab), only with the world queryable, and NEVER while cooking is active. The last
    // one is not an optimisation: it is what keeps the merge away from the state the cook loop is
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
        private object netCookAutoScanCoroutine = null;
        private int netCookAutoScanAddedLast = 0;
        private float netCookAutoScanLastAt = 0f;

        private const float NetCookAutoScanIntervalSeconds = 10f;

        // A scan right after arriving reads a half-streamed world. The capture path already has a
        // readiness gate for this; the interval just has to be long enough not to fight it.
        private const float NetCookAutoScanWorldSettleSeconds = 6f;

        internal string GetNetCookAutoScanStatus()
        {
            if (!this.netCookAutoScanEnabled)
            {
                return "Auto scan off.";
            }

            if (this.netCookEnabled)
            {
                return "Paused while cooking.";
            }

            if (this.netCookAutoScanCoroutine != null)
            {
                return "Scanning...";
            }

            float since = Time.unscaledTime - this.netCookAutoScanLastAt;
            if (this.netCookAutoScanLastAt <= 0f)
            {
                return "Waiting for first scan.";
            }

            return "Last scan " + since.ToString("F0", CultureInfo.InvariantCulture) + "s ago"
                + (this.netCookAutoScanAddedLast > 0
                    ? (", +" + this.netCookAutoScanAddedLast.ToString(CultureInfo.InvariantCulture))
                    : string.Empty)
                + (this.IsWorldObjectCacheDirty() ? ", world changed" : ", world idle")
                + ".";
        }

        // Driven from the Mass Cook tab update, which is already gated on that tab being visible.
        internal void ProcessNetCookAutoScan()
        {
            if (!this.netCookAutoScanEnabled || this.netCookAutoScanCoroutine != null)
            {
                return;
            }

            // Never while the cook loop owns the target list.
            if (this.netCookEnabled || this.netCookCaptureInProgress || this.netCookCaptureCoroutine != null)
            {
                return;
            }

            float now = Time.unscaledTime;
            if (now < this.nextNetCookAutoScanAt)
            {
                return;
            }

            if (!this.IsWorldReady || !this.IsNetCookRuntimeCaptureReady(out _))
            {
                // Not ready is not a failure; try again on the next tick rather than burning the
                // interval on a world that is still loading.
                this.nextNetCookAutoScanAt = now + NetCookAutoScanWorldSettleSeconds;
                return;
            }

            // The lifecycle edges tell us whether anything spawned or despawned since the last
            // sweep. Nothing changed means the previous result is still the answer, so the interval
            // passes without paying for a scan. This is what turns a fixed 10 s poll into something
            // that only works when the world actually moved.
            //
            // The first sweep always runs: the flag starts dirty, and a session that somehow saw no
            // edges would otherwise never scan at all.
            bool worldChanged = this.IsWorldObjectCacheDirty();
            if (!worldChanged && this.netCookAutoScanLastAt > 0f)
            {
                this.nextNetCookAutoScanAt = now + NetCookAutoScanIntervalSeconds;
                return;
            }

            this.ClearWorldObjectCacheDirty();
            this.nextNetCookAutoScanAt = now + NetCookAutoScanIntervalSeconds;
            this.netCookAutoScanCoroutine = ModCoroutines.Start(this.NetCookAutoScanRoutine());
        }

        private IEnumerator NetCookAutoScanRoutine()
        {
            // One frame of breathing room before the heavy walk, so the scan never lands in the
            // same frame as the click that opened the tab.
            yield return null;

            int added = 0;
            List<NetCookTargetContext> discovered = new List<NetCookTargetContext>(64);
            string status = string.Empty;

            bool ok = false;
            try
            {
                // registerTargets:false — see the header. Discovery must not write the registry.
                ok = this.TryResolveNetCookContextsFromCookBuildComponents(discovered, false, out status);
            }
            catch (Exception ex)
            {
                this.NetCookLog("auto scan threw: " + ex.Message);
                ok = false;
            }

            if (ok && discovered.Count > 0)
            {
                yield return null;   // hand a frame back before mutating the working set

                added = this.MergeNetCookAutoScanTargets(discovered);
            }

            this.netCookAutoScanAddedLast = added;
            this.netCookAutoScanLastAt = Time.unscaledTime;
            this.netCookAutoScanCoroutine = null;

            if (added > 0)
            {
                this.NetCookLog("auto scan merged " + added + " new stove(s); set=" + this.netCookTargets.Count + ".");
                // Positions are resolved during the merge, so the markers can refresh from cache.
                this.SyncNetCookCaptureDebugEsp();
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

                // A newly discovered stove of a different cooker type cannot cook the selected
                // recipe; letting it in would make the set inconsistent with the recipe list.
                if (this.netCookCookerType > 0 && candidate.CookerType > 0
                    && candidate.CookerType != this.netCookCookerType)
                {
                    continue;
                }

                if (!present.Add(candidate.CookerNetId + ":" + candidate.LevelObjectNetId))
                {
                    continue;
                }

                if (this.netCookTargets.Count >= NetCookMaxCaptureTargets && !this.netCookRememberStoves)
                {
                    break;
                }

                this.netCookTargets.Add(candidate);
                added++;
            }

            // First stoves ever seen: adopt the cooker identity so the recipe list can build.
            if (added > 0 && this.netCookCookerStaticId <= 0 && this.netCookTargets.Count > 0)
            {
                NetCookTargetContext primary = this.netCookTargets[0];
                this.netCookCookerNetId = primary.CookerNetId;
                this.netCookCookerStaticId = primary.CookerStaticId;
                this.netCookCookerType = primary.CookerType;
                this.netCookLevelObjectNetId = primary.LevelObjectNetId;
                this.InvalidateNetCookRecipeCache();
            }

            return added;
        }
    }
}
