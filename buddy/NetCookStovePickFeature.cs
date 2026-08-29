using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace HeartopiaMod
{
    // ============================================================================================
    // MASS COOK STOVE PICKING — point at a stove in the world and click it to take it out of the
    // cook set, or put it back.
    //
    // WHY PROJECTION AND NOT A RAYCAST. UnityEngine.Physics is permanently blind in this game:
    // XDT ships its own collider registry and there are no Unity colliders to hit (measured, see
    // HeartopiaComplete.AutoEatRepair.cs). The game's own PhysicsExtension.RaycastNonAlloc IS
    // reachable and would give an exact hit, but it costs a six-link AuraMono chain per click
    // (wrapper alloc, raycast, boxed hit read, collider lookup, level-object lookup, netId read),
    // each link returning pointers a moving GC can relocate, on the surface that kills the process
    // without a dump. The stove positions are ALREADY in managed memory, refreshed on capture, and
    // stoves do not move. Projecting them with WorldToScreenPoint and taking the nearest to the
    // cursor costs nothing native, cannot crash, and is the same trick the resource ESP already
    // runs for a hundred markers every frame.
    //
    // The precision difference is theoretical: two stoves whose screen positions are within a few
    // pixels of each other are ambiguous to the player too.
    //
    // WHAT A CLICK DOES. It never captures and never removes a target. It toggles membership in an
    // EXCLUSION set, and cooking skips excluded stoves. That keeps the capture pipeline, the
    // registry and Remember Stoves untouched: this is a view over the captured set, not another
    // way of building it.
    //
    // Exclusions are keyed by CookerNetId and are SESSION-ONLY, deliberately. netIds are
    // reassigned on every game start, so persisting them would silently exclude unrelated stoves
    // the next day.
    // ============================================================================================
    public partial class HeartopiaComplete
    {
        private readonly HashSet<uint> netCookExcludedCookerNetIds = new HashSet<uint>();
        private uint netCookHoverCookerNetId = 0U;
        private readonly HashSet<uint> netCookStoveExclusionScratch = new HashSet<uint>();
        private bool netCookStovePickPrevMouseDown = false;
        private float nextNetCookHoverScanAt = 0f;

        // Hover is a cursor-follow, so it has to be responsive, but it does not need frame rate:
        // 20 Hz is under the threshold where a pointer feels laggy and is a fifth of the work.
        private const float NetCookHoverScanIntervalSeconds = 0.05f;

        // Screen distance within which the cursor counts as pointing at a stove. Generous on
        // purpose: the anchor is the stove's origin, not its visual centre.
        private const float NetCookHoverScreenRadiusPixels = 64f;

        // Called when the Mass Cook tab stops being visible. Cheap and idempotent: the common case
        // is no hover to clear, which costs one comparison.
        internal void ClearNetCookStoveHover()
        {
            this.netCookStovePickPrevMouseDown = false;
            if (this.netCookHoverCookerNetId == 0U)
            {
                return;
            }

            this.netCookHoverCookerNetId = 0U;
            this.SyncNetCookCaptureDebugEsp(false);
        }

        internal bool IsNetCookTargetExcluded(uint cookerNetId)
        {
            return cookerNetId != 0U && this.netCookExcludedCookerNetIds.Contains(cookerNetId);
        }

        // Counts only exclusions that still refer to a captured stove.
        //
        // The set is keyed by netId and nothing removed entries when the captured list shrank, so a
        // Reset Capture (or a world change, which reassigns every netId) left stale ids behind and
        // "captured minus excluded" could go negative. Pruning against the live list is what makes
        // the count honest; doing it here keeps every caller correct without a separate hook.
        internal int GetNetCookExcludedCount()
        {
            if (this.netCookExcludedCookerNetIds.Count == 0)
            {
                return 0;
            }

            this.netCookStoveExclusionScratch.Clear();
            for (int i = 0; i < this.netCookTargets.Count; i++)
            {
                NetCookTargetContext target = this.netCookTargets[i];
                if (target != null && target.CookerNetId != 0U
                    && this.netCookExcludedCookerNetIds.Contains(target.CookerNetId))
                {
                    this.netCookStoveExclusionScratch.Add(target.CookerNetId);
                }
            }

            if (this.netCookStoveExclusionScratch.Count != this.netCookExcludedCookerNetIds.Count)
            {
                this.netCookExcludedCookerNetIds.Clear();
                foreach (uint id in this.netCookStoveExclusionScratch)
                {
                    this.netCookExcludedCookerNetIds.Add(id);
                }
            }

            return this.netCookExcludedCookerNetIds.Count;
        }

        // Excludes every captured stove, so the set starts empty and the player opts stoves IN by
        // clicking them. The opposite of the default, and the reason a "select all" exists.
        internal void ExcludeAllNetCookStoves()
        {
            for (int i = 0; i < this.netCookTargets.Count; i++)
            {
                NetCookTargetContext target = this.netCookTargets[i];
                if (target != null && target.CookerNetId != 0U)
                {
                    this.netCookExcludedCookerNetIds.Add(target.CookerNetId);
                }
            }

            this.SyncNetCookCaptureDebugEsp();
        }

        // Everything within radiusMeters of the player becomes active; the rest stays excluded.
        // This is the multi-select: pointing at forty stoves one by one is not a workflow.
        internal int SelectNetCookStovesNear(float radiusMeters)
        {
            Vector3 origin;
            if (!this.TryGetNetCookScanOrigin(out origin, out _))
            {
                return 0;
            }

            float sqrLimit = radiusMeters * radiusMeters;
            int selected = 0;
            for (int i = 0; i < this.netCookTargets.Count; i++)
            {
                NetCookTargetContext target = this.netCookTargets[i];
                if (target == null || target.CookerNetId == 0U || !target.HasWorldPosition)
                {
                    continue;
                }

                if ((target.WorldPosition - origin).sqrMagnitude <= sqrLimit)
                {
                    this.netCookExcludedCookerNetIds.Remove(target.CookerNetId);
                    selected++;
                }
                else
                {
                    this.netCookExcludedCookerNetIds.Add(target.CookerNetId);
                }
            }

            this.SyncNetCookCaptureDebugEsp(false);
            return selected;
        }

        internal void ClearNetCookStoveExclusions()
        {
            if (this.netCookExcludedCookerNetIds.Count == 0)
            {
                return;
            }

            this.netCookExcludedCookerNetIds.Clear();
            this.SyncNetCookCaptureDebugEsp();
        }

        // Driven from the Mass Cook tab's own OnUpdate, which is already gated on that sub-tab
        // being visible. Nothing here runs while the player is on another tab or has the menu
        // closed, which is also what makes a world click unambiguous: the only reason to click the
        // world with this tab open is to point at a stove.
        internal void ProcessNetCookStovePicking()
        {
            if (!this.netCookStovePickEnabled || this.netCookTargets.Count == 0)
            {
                if (this.netCookHoverCookerNetId != 0U)
                {
                    this.netCookHoverCookerNetId = 0U;
                    this.SyncNetCookCaptureDebugEsp(false);
                }

                // Keep the edge detector in sync while disabled, or a button held across the
                // transition reads as a fresh click the moment picking comes back on.
                this.netCookStovePickPrevMouseDown = false;
                return;
            }

            float now = Time.unscaledTime;
            if (now >= this.nextNetCookHoverScanAt)
            {
                this.nextNetCookHoverScanAt = now + NetCookHoverScanIntervalSeconds;
                uint hover = this.ResolveNetCookStoveUnderCursor();
                if (hover != this.netCookHoverCookerNetId)
                {
                    this.netCookHoverCookerNetId = hover;
                    // Redraw only. Re-resolving here would fire one AuraMono invoke per stove every
                    // time the cursor crosses a marker, which at 20 Hz over a dense cluster is a
                    // continuous stream of native calls and boxed Vector3s.
                    this.SyncNetCookCaptureDebugEsp(false);
                }
            }

            // Edge-triggered: holding the button must not toggle the same stove every frame.
            bool down = false;
            try
            {
                down = Input.GetMouseButton(0);
            }
            catch
            {
                down = false;
            }

            bool clicked = down && !this.netCookStovePickPrevMouseDown;
            this.netCookStovePickPrevMouseDown = down;

            if (!clicked || this.netCookHoverCookerNetId == 0U)
            {
                return;
            }

            // A click that lands on the mod's own window belongs to the window. The shell is a
            // modal panel, so anything inside its rect is UI, not world.
            if (this.IsPointerOverUguiShell())
            {
                return;
            }

            uint netId = this.netCookHoverCookerNetId;
            if (!this.netCookExcludedCookerNetIds.Remove(netId))
            {
                this.netCookExcludedCookerNetIds.Add(netId);
            }

            int active = this.netCookTargets.Count - this.netCookExcludedCookerNetIds.Count;
            this.netCookStatus = "Stoves: " + active.ToString(CultureInfo.InvariantCulture)
                + " of " + this.netCookTargets.Count.ToString(CultureInfo.InvariantCulture) + " active.";
            this.SyncNetCookCaptureDebugEsp(false);
        }

        // Nearest captured stove to the cursor, in screen space. Returns 0 when the cursor is not
        // near any of them.
        private uint ResolveNetCookStoveUnderCursor()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                return 0U;
            }

            Vector3 mouse;
            try
            {
                mouse = Input.mousePosition;
            }
            catch
            {
                return 0U;
            }

            uint best = 0U;
            float bestSqr = NetCookHoverScreenRadiusPixels * NetCookHoverScreenRadiusPixels;

            for (int i = 0; i < this.netCookTargets.Count; i++)
            {
                NetCookTargetContext target = this.netCookTargets[i];
                if (target == null || target.CookerNetId == 0U || !target.HasWorldPosition)
                {
                    continue;
                }

                Vector3 screen;
                try
                {
                    screen = cam.WorldToScreenPoint(target.WorldPosition);
                }
                catch
                {
                    continue;
                }

                // Behind the camera projects to a valid-looking point with negative z.
                if (screen.z <= 0f)
                {
                    continue;
                }

                float dx = screen.x - mouse.x;
                float dy = screen.y - mouse.y;
                float sqr = (dx * dx) + (dy * dy);
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    best = target.CookerNetId;
                }
            }

            return best;
        }

        // The shell is one modal panel; a click inside its rect is never a world click. Uses the
        // shell's own rect rather than EventSystem, which the overlay canvas deliberately opts out
        // of (no GraphicRaycaster).
        private bool IsPointerOverUguiShell()
        {
            try
            {
                UguiShellHandle shell = this.uguiShell;
                if (shell == null || shell.Window == null || shell.Window.PanelRt == null)
                {
                    return false;
                }

                GameObject root = shell.Window.Root;
                if (root == null || !root.activeInHierarchy)
                {
                    return false;
                }

                // Null camera is correct for a ScreenSpaceOverlay canvas, and matches how the
                // Bag/Warehouse grid hit-tests its own rects.
                return RectTransformUtility.RectangleContainsScreenPoint(
                    shell.Window.PanelRt, Input.mousePosition, null);
            }
            catch
            {
                // Fail closed: if the shell cannot be measured, treat the click as UI rather than
                // toggling a stove the player never aimed at.
                return true;
            }
        }
    }
}
