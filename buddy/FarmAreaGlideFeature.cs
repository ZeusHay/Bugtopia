using System;
using System.Collections;
using UnityEngine;

namespace HeartopiaMod
{
    // ============================================================================================
    // AREA GLIDE — cross the distance between farm areas in steps instead of one warp.
    //
    // THE OBSERVATION THIS IS BUILT ON, and it is the user's, not a theory of mine: arriving at a
    // far area by a single teleport leaves nodes that CANNOT be collected — not by the farm and not
    // by hand. Moving well away and coming back makes the same nodes collectable. So the problem is
    // not that the area has not finished loading; it is that a one-shot warp across the map leaves
    // the arrival in a state where the things there do not answer.
    //
    // I argued against this from theory first — "a teleport is instant, a glide only adds travel
    // time on top of the same streaming" — which was reasoning against evidence. The travel-time
    // objection is still real, so the glide is built to be fast rather than scenic: it covers the
    // distance in a handful of hops, not at walking speed.
    //
    // WHY STEPS AND NOT SPEED. There is no continuous movement API here that the server believes;
    // the mod moves the player by warping. So a "glide" is a sequence of short warps, each one
    // small enough to look like travel rather than a jump across the world. Short hops also let the
    // client stream the ground under the path in the order it expects.
    //
    // COST. FarmAreaGlideStepMeters at one step per frame: a 300 m leg is 6 hops, about a tenth of
    // a second. That is the budget this has to stay inside to be worth using at all.
    // ============================================================================================
    public partial class HeartopiaComplete
    {
        // Long enough that a leg is a few hops, short enough that each hop is local travel rather
        // than a map-crossing jump.
        private const float FarmAreaGlideStepMeters = 50f;

        // Below this the warp was never the problem: a short relocation lands inside terrain that
        // is already streamed.
        private const float FarmAreaGlideMinDistance = 80f;

        // Hard ceiling on hops, so a pathological distance cannot turn into a long animation.
        private const int FarmAreaGlideMaxSteps = 24;

        private object farmAreaGlideCoroutine;
        private Vector3 farmAreaGlideTarget;
        private string farmAreaGlideName = string.Empty;

        internal bool IsFarmAreaGliding
        {
            get { return this.farmAreaGlideCoroutine != null; }
        }

        // True when the glide took the job. False means the caller should warp as before.
        private bool TryBeginFarmAreaGlide(Vector3 target, string name)
        {
            if (!this.farmAreaGlideEnabled || this.farmAreaGlideCoroutine != null)
            {
                return false;
            }

            GameObject player = GetPlayer();
            if (player == null)
            {
                return false;
            }

            float distance = Vector3.Distance(player.transform.position, target);
            if (distance < FarmAreaGlideMinDistance)
            {
                return false;
            }

            this.farmAreaGlideTarget = target;
            this.farmAreaGlideName = name ?? "?";
            this.farmAreaGlideCoroutine = ModCoroutines.Start(this.FarmAreaGlideRoutine(distance));
            return true;
        }

        private IEnumerator FarmAreaGlideRoutine(float distance)
        {
            float started = Time.unscaledTime;
            int steps = Mathf.Clamp(Mathf.CeilToInt(distance / FarmAreaGlideStepMeters), 1, FarmAreaGlideMaxSteps);
            Vector3 target = this.farmAreaGlideTarget;

            for (int i = 1; i <= steps; i++)
            {
                GameObject player = GetPlayer();
                if (player == null)
                {
                    break;
                }

                // Recomputed from the CURRENT position every step rather than pre-planned: the game
                // may snap the player during the leg (terrain, a collider, its own correction), and
                // a pre-planned path would fight that instead of continuing from where we are.
                Vector3 here = player.transform.position;
                float remaining = Vector3.Distance(here, target);
                if (remaining <= FarmAreaGlideStepMeters || i == steps)
                {
                    break;
                }

                Vector3 next = Vector3.MoveTowards(here, target, FarmAreaGlideStepMeters);
                this.TeleportTo(next);
                yield return null;
            }

            // The last hop is the real one: full warp with rotation and the settle nudge, so the
            // arrival is identical to what the ordinary path produces.
            this.TeleportToLocation(target);

            ModLogger.Msg($"[FarmGlide] {this.farmAreaGlideName}: {distance:F0}m in {steps} hop(s), {Time.unscaledTime - started:F2}s.");
            this.farmAreaGlideCoroutine = null;
        }

        internal void CancelFarmAreaGlide()
        {
            if (this.farmAreaGlideCoroutine != null)
            {
                try { ModCoroutines.Stop(this.farmAreaGlideCoroutine); } catch { }
                this.farmAreaGlideCoroutine = null;
            }
        }
    }
}
