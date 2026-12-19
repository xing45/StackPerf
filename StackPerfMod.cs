using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using MelonLoader;
using ModSettingsHub.Api;
using UnityEngine;
using UnityEngine.Animations;
using Il2CppPool = Il2CppInterop.Runtime.Runtime.Il2CppObjectPool;

[assembly: MelonInfo(typeof(StackPerf.StackPerfMod), "StackPerf", "2.3.2", "Administrator")]
[assembly: MelonGame("gogh Japan", "gogh")]

namespace StackPerf
{
    /// <summary>
    /// Bakes static stacking constraints. Merged design: StackPerf 1.x hardening
    /// + ConstraintBaker by kasa (https://github.com/luminelcy/gogh-ConstraintBaker).
    ///
    /// gogh binds every placed child item to its parent zone with a ParentConstraint
    /// (RoomPlaceZoneIdLinkage); a tall stack becomes a deep chain that evaluates
    /// every frame (measured: 254 awake = 7 fps vs asleep = 40 fps).
    ///
    /// Version 1.x slept constraints scene-wide and woke them by transform
    /// fingerprints. That deadlocked three real cases:
    ///   - the avatar's own ParentConstraint (AvatarTransformChanger) got slept, and
    ///     avatar motion is APPLIED through that constraint, so its transform never
    ///     changes -&gt; the wake never fires -&gt; character frozen / interaction dead;
    ///   - motor furniture (spinner item: RoomItemAnimatorRotationBehaviour drives a
    ///     child THROUGH its constraint) froze the same way;
    ///   - any interaction that moves a source and lets the constraint carry the pose
    ///     dies while disabled with no wake possible.
    ///
    /// Version 2 only touches what the game creates purely for stacking:
    ///   scope    = the 'SceneContext/RoomObjectParent' subtree only (avatar, camera
    ///              and other scene objects are never seen);
    ///   node     = must be named '*_Constraint' (game-generated binding nodes, name
    ///              built by RoomPlaceZoneIdLinkage.BuildParentConstraintName);
    ///              other nodes - including the avatar's - are kept;
    ///   binding  = sourceCount must be exactly 1; source and owner item root
    ///              (P_RoomItem_* / P_RoomBase_*) must exist, else keep;
    ///   motor    = if the SOURCE's owner item has an Animator or the rotation motor
    ///              behaviour at its root or under 'RoomItemsParent' / 'RoomItemParameters'
    ///              (stacked children below 'RoomItemsParent' are payload, and a 'Model'
    ///              mesh Animator cannot move the constraint frame - both are skipped),
    ///              it is kept alive forever: spinner stacks keep rotating correctly;
    ///   rest     = bake: snapshot the source pose relative to the constraint node's
    ///              parent, then enabled = false. The pose is carried by the scene
    ///              hierarchy, and rigid motion of the whole tower does not change
    ///              the source-relative pose, so drags / edit-rotate / being carried
    ///              by a motor do not invalidate a bake;
    ///   watchdog = every WatchdogSeconds compare baked snapshots; drift means a
    ///              motion source the rules missed -&gt; re-enable it, keep it alive
    ///              permanently, never oscillate (self-healing).
    ///
    /// Constraints disabled by somebody else (game drag, other mods) are left alone;
    /// if they get re-enabled they are reclassified on the next rescan. With
    /// ConstraintBaker installed too both mods fail toward "keep the constraint",
    /// so they cannot fight - but installing only one is enough.
    ///
    /// Interop notes (verified against this game's assemblies / runtime):
    ///   - generic Object.FindObjectsByType&lt;T&gt; NREs at MethodInfoStoreGeneric
    ///     static-init in this game, so component search uses the NON-generic
    ///     GetComponentsInChildren(Il2CppSystem.Type, bool) overload;
    ///   - Il2CppType.From(typeof(T), throwOnFailure: false) + Il2CppObjectPool.Get
    ///     build correctly-typed wrappers (cold-cache array elements arrive as the
    ///     base type, a C# `as` would fail silently);
    ///   - zero game-assembly references: the motor script is recognised by its real
    ///     il2cpp class name, so game updates that move/rename C# types cannot break
    ///     this mod (failure direction: keep the constraint = keep the game correct);
    ///   - F9 is read with Win32 GetAsyncKeyState because the old Unity Input class
    ///     throws when the new Input System is active.
    /// </summary>
    public class StackPerfMod : MelonMod
    {
        const int VK_F9 = 0x78;
        const int VK_F2 = 0x71;
        const int VK_F1 = 0x70;
        const int VK_CONTROL = 0x11;
        const string RootPath = "SceneContext/RoomObjectParent";
        const string ConstraintNodeSuffix = "_Constraint";
        const string MoverBehaviourName = "RoomItemAnimatorRotationBehaviour";
        const string StackedChildrenName = "RoomItemsParent";
        const string ModelBranchName = "Model";
        const float ReportInterval = 10f;

        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vKey);

        static MelonPreferences_Category _cat;
        static MelonPreferences_Entry<bool> _enabled;
        static MelonPreferences_Entry<float> _rescanSeconds;
        static MelonPreferences_Entry<float> _maxRescanSeconds;
        static MelonPreferences_Entry<float> _watchdogSeconds;
        static MelonPreferences_Entry<float> _posEps;
        static MelonPreferences_Entry<float> _rotEpsDeg;
        static MelonPreferences_Entry<bool> _logStats;
        static MelonPreferences_Entry<AnimatorCullingMode> _cullMode;
        static MelonPreferences_Entry<bool> _overlay;

        // Set once if the ParentConstraint il2cpp type itself is unusable.
        static bool _typeMissingReported;

        /// <summary>Source pose at bake time, stored in the constraint node's parent space.</summary>
        sealed class Snapshot
        {
            public ParentConstraint Pc;
            public Transform Source;
            public Transform NodeParent;
            public Vector3 RelPos;
            public Quaternion RelRot;

            // Unity fake-null: destroyed objects compare == null (native-side check),
            // which also protects against pointer reuse after a scene unload.
            public bool Broken
            {
                get { return Pc == null || Source == null || NodeParent == null; }
            }

            public static Snapshot Of(ParentConstraint pc)
            {
                if (pc.sourceCount != 1) return null;
                var src = pc.GetSource(0).sourceTransform;
                var nodeParent = pc.transform != null ? pc.transform.parent : null;
                if (src == null || nodeParent == null) return null;

                return new Snapshot
                {
                    Pc = pc,
                    Source = src,
                    NodeParent = nodeParent,
                    RelPos = nodeParent.InverseTransformPoint(src.position),
                    RelRot = Quaternion.Inverse(nodeParent.rotation) * src.rotation,
                };
            }

            /// <summary>True when the source no longer sits where it was baked.
            /// Rigid motion (whole tower carried by a motor, dragging) does not trigger it.</summary>
            public bool Drifted(float posEps, float rotEpsDeg)
            {
                var pos = NodeParent.InverseTransformPoint(Source.position);
                var rot = Quaternion.Inverse(NodeParent.rotation) * Source.rotation;
                return (pos - RelPos).magnitude > posEps
                       || Quaternion.Angle(rot, RelRot) > rotEpsDeg;
            }
        }

        // Keys are pointers, values are wrappers kept only for liveness checks
        // (IL2CPP wrapper instances are not identity-stable across calls).
        readonly Dictionary<IntPtr, Snapshot> _baked = new Dictionary<IntPtr, Snapshot>();
        readonly Dictionary<IntPtr, ParentConstraint> _keepLive = new Dictionary<IntPtr, ParentConstraint>();

        // Mover classification is a prefab property (identical for every instance), so cache
        // it per item-prefab name instead of re-walking the same subtree for every placement.
        readonly Dictionary<string, bool> _moverByPrefab = new Dictionary<string, bool>();

        Transform _root;
        bool _active;
        bool _bakeOn = true;
        string _lastScene = "";
        string _reportedScene;
        float _nextRescan;
        float _nextWatchdog;
        float _nextReport;
        float _rescanInterval;   // current adaptive interval (base .. max)
        float _dtSum;
        float _maxFrameMs;       // worst frame delta since the last report (LogStats only)
        float _maxRescanMs;      // worst full-rescan cost since the last report (LogStats only)
        float _lastHitchTime;    // last frame-hitch timestamp (LogStats only)
        int _dtCount;
        int _recovered;
        int _lastLoggedBaked = -1;
        int _lastLoggedKept = -1;
        string _lastErrHead = "";
        float _lastErrTime = -120f;
        int _lastCulledCount = -1;

        // in-game overlay
        Texture2D _overlayBg;
        GUIStyle _overlayStyle;
        bool _overlayReady;
        bool _overlayKeyDown;
        float _overlayNext;
        string _overlayText = "";

        // Hub 里可改键（默认 = 原来硬编码的键）
        static readonly HotkeySpec HkBake = new HotkeySpec("bake", "烘焙静态约束", KeyCode.F9);
        static readonly HotkeySpec HkVerbose = new HotkeySpec("verbose", "详细日志", KeyCode.F2);
        static readonly HotkeySpec HkOverlay = new HotkeySpec("overlay", "帧率浮层", KeyCode.F1, HotkeyMods.Ctrl);

        public override void OnInitializeMelon()
        {
            try { HotkeyStore.Register(new SimpleHotkeys("StackPerf", false, HkBake, HkVerbose, HkOverlay)); } catch { }
            _cat = MelonPreferences.CreateCategory("StackPerf", "Bake static stacking ParentConstraints");
            _enabled = _cat.CreateEntry("Enabled", true, "Enabled",
                "Master switch. Turning it off restores every baked constraint.");
            _rescanSeconds = _cat.CreateEntry("RescanSeconds", 3.0f, "RescanSeconds",
                "Base (minimum) interval between full rescans. A full rescan walks the whole room hierarchy, so the actual interval backs off towards MaxRescanSeconds while nothing changes, and snaps back here on any change, F9, or scene load.");
            _maxRescanSeconds = _cat.CreateEntry("MaxRescanSeconds", 30.0f, "MaxRescanSeconds",
                "Upper bound for the idle rescan interval. Letting an unchanged room drift up to this value removes the periodic hitch caused by hammering the whole hierarchy every few seconds.");
            _watchdogSeconds = _cat.CreateEntry("WatchdogSeconds", 5.0f, "WatchdogSeconds",
                "How often baked constraints are checked for source-pose drift.");
            _posEps = _cat.CreateEntry("PositionEpsilon", 0.0001f, "PositionEpsilon",
                "Metres. Source drift beyond this (in node-parent space) = a motion source we missed.");
            _rotEpsDeg = _cat.CreateEntry("RotationEpsilonDeg", 0.05f, "RotationEpsilonDeg",
                "Degrees. Source drift beyond this = a motion source we missed.");
            EnsureXmLog();
            _logStats = _xmLog;   // shared with MultiHair / ManualRoomId
            _cullMode = _cat.CreateEntry("AnimatorCullMode", AnimatorCullingMode.CullCompletely, "AnimatorCullMode",
                "Culling mode applied to room item mesh ('Model') Animators so off-screen items stop animating. CullCompletely saves the most (may pop slightly when coming into view); CullUpdateTransforms is gentler (state keeps advancing); AlwaysAnimate disables this. Root/spinner animators are never touched.");
            _overlay = _cat.CreateEntry("Overlay", true, "Overlay",
                "Show a small frame-rate / bake readout in the top-left corner. Ctrl+F1 toggles it at runtime.");
            MelonLogger.Msg("StackPerf 2.3.2 loaded. F9 = bake on/off, F2 = stats log, Ctrl+F1 = overlay.");
        }

        // --- Unified verbose log: shared with MultiHair and ManualRoomId. ---
        // F2 flips one [XingMang] VerboseLog entry; a shared frame stamp makes only the first
        // mod that sees the press flip it, so one press can never leave them half on / half off.
        static MelonPreferences_Entry<bool> _xmLog;
        static MelonPreferences_Entry<float> _xmTime;

        static void EnsureXmLog()
        {
            if (_xmLog != null) return;
            try
            {
                MelonPreferences_Category cat = MelonPreferences.CreateCategory("XingMang");
                _xmLog = cat.GetEntry<bool>("VerboseLog");
                if (_xmLog == null)
                    _xmLog = cat.CreateEntry("VerboseLog", false, "VerboseLog",
                        "Master verbose log for XingMang mods (MultiHair, ManualRoomId, StackPerf). F2 toggles all of them together.");
                _xmTime = cat.GetEntry<float>("ToggleTime");
                if (_xmTime == null)
                    _xmTime = cat.CreateEntry("ToggleTime", -999f, "ToggleTime", "internal: debounces the shared F2 toggle");
                _xmTime.Value = -999f;   // session start: a stale value must not look like a recent toggle
            }
            catch (Exception e) { MelonLogger.Warning("[XingMang] shared log prefs: " + e.Message); }
        }

        static bool ToggleXmLog()
        {
            EnsureXmLog();
            if (_xmLog == null) return false;
            try
            {
                // One key press can surface on different frames in different mods (Unity input
                // vs GetAsyncKeyState), so coalesce anything within 0.25 s into a single flip.
                float now = Time.realtimeSinceStartup;
                if (Mathf.Abs(now - _xmTime.Value) < 0.25f) return false;
                _xmTime.Value = now;
                _xmLog.Value = !_xmLog.Value;
                return true;
            }
            catch { return false; }
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            _lastScene = sceneName ?? "";
            _root = null;                       // old scene objects are gone; re-find
            _moverByPrefab.Clear();             // prefab classifications are scene-local
            _rescanInterval = 0f;               // snap back to the base interval
            _nextRescan = Time.unscaledTime;    // re-evaluate immediately
        }

        public override void OnUpdate()
        {
            float now = Time.unscaledTime;

            // Config off = full stop, and anything we baked goes back to normal.
            if (!_enabled.Value)
            {
                if (_baked.Count > 0) RestoreAll("Enabled = false");
                return;
            }

            if (HotkeyStore.Down("StackPerf", HkBake))
            {
                try { ToggleBake(); }
                catch (Exception ex) { MaybeLogError("F9 failed", ex); }
            }

            if (HotkeyStore.Down("StackPerf", HkVerbose))
            {
                try
                {
                    if (ToggleXmLog())
                        MelonLogger.Msg("[F2] unified verbose " + (_logStats.Value ? "ON" : "OFF"));
                }
                catch (Exception ex) { MaybeLogError("F2 failed", ex); }
            }

            // Ctrl+F1 toggles the overlay. Edge-detect the DOWN bit (not the shared
            // "pressed this frame" bit) so another mod reading F1 cannot consume it.
            bool overlayKey = HotkeyStore.Held("StackPerf", HkOverlay);
            if (overlayKey && !_overlayKeyDown)
            {
                try
                {
                    _overlay.Value = !_overlay.Value;
                    MelonPreferences.Save();
                    MelonLogger.Msg("[Ctrl+F1] overlay " + (_overlay.Value ? "ON" : "OFF"));
                }
                catch (Exception ex) { MaybeLogError("Ctrl+F1 failed", ex); }
            }
            _overlayKeyDown = overlayKey;

            if (!_bakeOn) return;

            if (_active && _logStats.Value)
            {
                float frameMs = Time.unscaledDeltaTime * 1000f;
                _dtSum += Time.unscaledDeltaTime;
                if (frameMs > _maxFrameMs) _maxFrameMs = frameMs;
                _dtCount++;
                if (frameMs >= 100f)
                {
                    float gap = now - _lastHitchTime;
                    _lastHitchTime = now;
                    MelonLogger.Msg($"[HITCH] {frameMs:F0} ms at t={now:F2} (gap {gap:F2}s)");
                }
            }

            if (now >= _nextRescan) Rescan(now);
            if (_active && now >= _nextWatchdog) Watchdog(now);
            if (_active && _logStats.Value && now >= _nextReport) Report(now);
        }

        /// <summary>Top-left frame-rate / bake readout (F8). Same idea as GoghPerf's overlay,
        /// but owned by this mod so there is no third-party constraint-sleeping conflict.</summary>
        public override void OnGUI()
        {
            if (!_overlay.Value) return;
            try
            {
                // The background texture is referenced only by this managed field, so
                // Resources.UnloadUnusedAssets (the game on scene load, BackgroundSaver while
                // unfocused) can destroy it while _overlayReady still says "ready". Drawing with
                // a null texture then logs one Unity warning PER OnGUI call (measured 2026-10-04:
                // 315k warnings = 73% of a 154 MB Player.log, and it tanked the frame rate).
                if (!_overlayReady || _overlayBg == null || _overlayStyle == null) InitOverlayStyle();
                if (_overlayBg == null || _overlayStyle == null) return;

                // Rebuild the readout a few times a second instead of allocating a string every
                // OnGUI call (OnGUI runs more than once per frame).
                float now = Time.unscaledTime;
                if (now >= _overlayNext)
                {
                    _overlayNext = now + 0.25f;
                    float dt = Time.smoothDeltaTime;
                    float ms = dt * 1000f;
                    float fps = dt > 0f ? 1f / dt : 0f;
                    int cap = Application.targetFrameRate;
                    string capStr = cap > 0 ? cap.ToString() : (QualitySettings.vSyncCount > 0 ? "vsync" : "off");
                    _overlayText = fps.ToString("F0") + " fps   " + ms.ToString("F1") + " ms   baked "
                                   + _baked.Count + " / kept " + _keepLive.Count + "   cap " + capStr;
                }
                var rect = new Rect(8f, 8f, 470f, 24f);
                GUI.DrawTexture(rect, _overlayBg);
                GUI.Label(rect, _overlayText, _overlayStyle);
            }
            catch { }
        }

        void InitOverlayStyle()
        {
            if (_overlayBg == null)
            {
                _overlayBg = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                // Nothing else references this runtime texture, so asset unloading would free it
                // and the next frame would draw null. Keep it alive explicitly.
                _overlayBg.hideFlags = HideFlags.DontUnloadUnusedAsset;
                _overlayBg.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.55f));
                _overlayBg.Apply();
            }
            if (_overlayStyle == null)
            {
                _overlayStyle = new GUIStyle(GUI.skin.label);
                _overlayStyle.fontSize = 14;
                _overlayStyle.alignment = TextAnchor.MiddleLeft;
                _overlayStyle.padding = new RectOffset(6, 6, 0, 0);
                _overlayStyle.normal.textColor = Color.white;
            }
            _overlayReady = true;
        }

        Transform Root()
        {
            // Cached; Unity fake-null makes a destroyed root trigger a re-find.
            if (_root != null) return _root;
            var go = GameObject.Find(RootPath);
            if (go == null) return null;
            _root = go.transform;
            return _root;
        }

        /// <summary>Full rescan: pick up new placements, prune dead entries,
        /// reclassify anything the game or another mod re-enabled.
        /// The timer ALWAYS advances (finally) and errors are rate-limited, so a
        /// failure can never turn into console spam.</summary>
        void Rescan(float now)
        {
            float baseIv = Mathf.Max(0.5f, _rescanSeconds.Value);
            float capIv = Mathf.Max(baseIv, _maxRescanSeconds.Value);
            bool changed = false;
            var sw = _logStats.Value ? System.Diagnostics.Stopwatch.StartNew() : null;
            try
            {
                var root = Root();
                if (root == null)
                {
                    if (_active)
                    {
                        _active = false;
                        _reportedScene = null;
                        if (_logStats.Value) MelonLogger.Msg($"scene '{_lastScene}': no '{RootPath}' -> StackPerf idle");
                    }
                    return;   // finally backs the timer off: idle scenes stop re-searching
                }

                var pcs = Collect(root);
                if (pcs == null) return;

                if (!_active)
                {
                    _active = true;
                    changed = true;
                    _nextWatchdog = now + Mathf.Max(0.5f, _watchdogSeconds.Value);
                    _nextReport = now + ReportInterval;
                    _dtSum = 0f;
                    _dtCount = 0;
                    _maxFrameMs = 0f;
                    _maxRescanMs = 0f;
                    _recovered = 0;
                    _lastLoggedBaked = -1;
                    _lastLoggedKept = -1;
                }
                if (_reportedScene != _lastScene)
                {
                    _reportedScene = _lastScene;
                    changed = true;
                    if (_logStats.Value) MelonLogger.Msg($"scene '{_lastScene}': baking static stacking constraints");
                }

                // Drop entries whose objects died (removed items, scene changes).
                // The Unity fake-null check keeps a recycled pointer from passing as live.
                var stale = new List<IntPtr>();
                foreach (var kv in _baked)
                    if (kv.Value.Broken) stale.Add(kv.Key);
                if (stale.Count > 0)
                {
                    changed = true;
                    foreach (var p in stale) _baked.Remove(p);
                }
                stale.Clear();
                foreach (var kv in _keepLive)
                    if (kv.Value == null) stale.Add(kv.Key);
                if (stale.Count > 0)
                {
                    changed = true;
                    foreach (var p in stale) _keepLive.Remove(p);
                }
                stale.Clear();

                int baked = 0, kept = 0;

                for (int i = 0; i < pcs.Count; i++)
                {
                    var pc = pcs[i];
                    if (pc == null) continue;
                    try
                    {
                        IntPtr ptr = pc.Pointer;

                        if (_baked.ContainsKey(ptr))
                        {
                            if (!pc.enabled) { baked++; continue; }
                            _baked.Remove(ptr);   // re-enabled by game/other mod -> reclassify
                            changed = true;
                        }
                        if (_keepLive.ContainsKey(ptr)) { kept++; continue; }
                        if (!pc.enabled) continue;   // somebody else disabled it: not ours to touch

                        if (ShouldKeepLive(pc)) { _keepLive[ptr] = pc; kept++; changed = true; continue; }

                        var snap = Snapshot.Of(pc);
                        if (snap == null) { _keepLive[ptr] = pc; kept++; changed = true; continue; }  // odd structure: keep

                        _baked[ptr] = snap;
                        pc.enabled = false;
                        baked++;
                        changed = true;
                    }
                    catch (Exception ex)
                    {
                        MaybeLogError("classify failed", ex);
                    }
                }

                if (_logStats.Value && (baked != _lastLoggedBaked || kept != _lastLoggedKept))
                {
                    _lastLoggedBaked = baked;
                    _lastLoggedKept = kept;
                    MelonLogger.Msg($"bake: {baked} baked / {kept} kept alive");
                }

                // Off-screen mesh animators are a sustained per-frame cost; cull them only
                // when the room content changed (scene load / placement), never every rescan.
                if (changed) ApplyAnimatorCulling(root);
            }
            catch (Exception ex)
            {
                MaybeLogError("Rescan failed", ex);
            }
            finally
            {
                if (sw != null)
                {
                    sw.Stop();
                    float ms = (float)sw.Elapsed.TotalMilliseconds;
                    if (ms > _maxRescanMs) _maxRescanMs = ms;
                }

                // Adaptive cadence: a rescan walks the whole room hierarchy, so an
                // unchanged room backs off towards the cap instead of hammering the
                // hierarchy every few seconds; any change snaps back to the base.
                if (changed || _rescanInterval <= 0f)
                    _rescanInterval = baseIv;
                else
                    _rescanInterval = Mathf.Min(Mathf.Max(_rescanInterval, baseIv) * 1.5f, capIv);

                _nextRescan = now + _rescanInterval;
            }
        }

        /// <summary>Non-generic component search. The generic FindObjectsByType&lt;T&gt;
        /// crashes in this game (MethodInfoStoreGeneric static-init NRE), so the pattern
        /// proven in 1.0.1+ is kept: Il2CppType.From(t, false) + non-generic overload
        /// + Il2CppObjectPool.Get for correctly-typed wrappers.</summary>
        static List<ParentConstraint> Collect(Transform root)
        {
            var t = Il2CppType.From(typeof(ParentConstraint), false);
            if (t == null)
            {
                if (!_typeMissingReported)
                {
                    _typeMissingReported = true;
                    MelonLogger.Error("ParentConstraint il2cpp type is unavailable - cannot bake anything.");
                }
                return null;
            }

            var arr = root.GetComponentsInChildren(t, true);
            if (arr == null) return null;

            // Il2CppReferenceArray<Component>: iterate like 1.0.1+ did with
            // FindObjectsByType results. Elements arrive wrapped as the base type
            // (Component) on a cold cache, so build the typed wrapper from the pointer.
            var list = new List<ParentConstraint>(arr.Length);
            foreach (var o in arr)
            {
                if (o == null) continue;
                var pc = Il2CppPool.Get<ParentConstraint>(o.Pointer);
                if (pc != null) list.Add(pc);
            }
            return list;
        }

        /// <summary>Keep the constraint alive when anything about it is not a plain
        /// static stacking binding. Every failure direction is "keep".</summary>
        bool ShouldKeepLive(ParentConstraint pc)
        {
            var node = pc.transform;
            if (node == null) return true;

            // Only the game's stacking binding nodes; the avatar's constraint and
            // anything else keeps its name and is never touched.
            string node_name = node.name;
            if (node_name == null || !node_name.EndsWith(ConstraintNodeSuffix, StringComparison.Ordinal))
                return true;
            if (pc.sourceCount != 1) return true;

            var src = pc.GetSource(0).sourceTransform;
            if (src == null) return true;

            var owner = OwnerItemRoot(src);
            if (owner == null) return true;   // source hangs off the room/scene, not an item

            // Prefab-level cache: every instance of a prefab has the same movers, so classify
            // each prefab name once instead of walking the same subtree for every placement.
            string key = owner.name;
            bool mover;
            if (!_moverByPrefab.TryGetValue(key, out mover))
            {
                mover = SubtreeHasMover(owner);
                _moverByPrefab[key] = mover;
            }
            return mover;
        }

        /// <summary>Walk up from the source to the placing item's root
        /// (P_RoomItem_12345 / P_RoomBase_00001). Null = not part of any item.</summary>
        static Transform OwnerItemRoot(Transform source)
        {
            for (var cur = source; cur != null; cur = cur.parent)
            {
                string n = cur.name;
                if (n == null) continue;
                // trailing underscore keeps lookalikes (P_RoomItemModel_*) out
                if (n.StartsWith("P_RoomItem_", StringComparison.Ordinal) ||
                    n.StartsWith("P_RoomBase_", StringComparison.Ordinal))
                    return cur;
            }
            return null;
        }

        /// <summary>Does the item have something that can move the constraint frame?
        /// Children below 'RoomItemsParent' are stacked payload (not a reason to keep the
        /// mount live), and the 'Model' mesh branch cannot move the constraint node or its
        /// source, so both are skipped. Any error returns true (keep the constraint).</summary>
        bool SubtreeHasMover(Transform root)
        {
            try
            {
                var animatorT = Il2CppType.From(typeof(Animator), false);
                var scriptT = Il2CppType.From(typeof(MonoBehaviour), false);
                var stack = new Stack<Transform>();
                stack.Push(root);
                int visited = 0;

                while (stack.Count > 0 && visited < 20000)
                {
                    var t = stack.Pop();
                    if (t == null) continue;
                    visited++;

                    if (CountComponents(t, animatorT) > 0) return true;
                    if (HasMotorScript(t, scriptT)) return true;

                    for (int i = 0; i < t.childCount; i++)
                    {
                        var c = t.GetChild(i);
                        if (c == null) continue;
                        if (c.name == StackedChildrenName) continue;
                        // A mover under 'Model' (the animated mesh) cannot move the constraint
                        // frame: the constraint node lives under 'RoomItemsParent' and its source
                        // under 'RoomItemParameters', both siblings of 'Model', and an Animator
                        // only binds transforms inside its own subtree. Skipping this branch
                        // removes the full bone-hierarchy walk that dominated the first bake pass.
                        if (c.name == ModelBranchName) continue;
                        stack.Push(c);
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                MaybeLogError("mover check failed", ex);
                return true;
            }
        }

        /// <summary>Cull room item mesh animators while their renderer is off-screen.
        /// Only the 'Model' branch is touched: a root Animator can drive the stacking frame,
        /// and the spinner items' root animator is gameplay rotation (never culled). Unity
        /// then performs the visibility test itself, using the configured culling mode.</summary>
        void ApplyAnimatorCulling(Transform root)
        {
            if (_cullMode.Value == AnimatorCullingMode.AlwaysAnimate) return;
            try
            {
                var t = Il2CppType.From(typeof(Animator), false);
                if (t == null) return;
                var arr = root.GetComponentsInChildren(t, true);
                if (arr == null) return;

                int n = 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    var o = arr[i];
                    if (o == null) continue;
                    var an = Il2CppPool.Get<Animator>(o.Pointer);
                    if (an == null) continue;
                    if (!IsUnderModelBranch(an.transform)) continue;
                    try { an.cullingMode = _cullMode.Value; n++; } catch { }
                }
                if (n != _lastCulledCount)
                {
                    _lastCulledCount = n;
                    if (n > 0 && _xmLog != null && _xmLog.Value) MelonLogger.Msg($"[CULL] {_cullMode.Value} set on {n} room mesh animators");
                }
            }
            catch (Exception ex) { MaybeLogError("animator culling failed", ex); }
        }

        /// <summary>True when the transform sits under a 'Model' node of its item, i.e. the
        /// visual mesh branch (item root = P_RoomItem_* / P_RoomBase_*).</summary>
        static bool IsUnderModelBranch(Transform t)
        {
            for (var cur = t; cur != null; cur = cur.parent)
            {
                string n = cur.name;
                if (n == null) continue;
                if (n == ModelBranchName) return true;
                if (n.StartsWith("P_RoomItem_", StringComparison.Ordinal) ||
                    n.StartsWith("P_RoomBase_", StringComparison.Ordinal))
                    return false;   // reached the item root without passing 'Model'
            }
            return false;
        }

        static int CountComponents(Transform t, Il2CppSystem.Type type)
        {
            if (type == null) return 0;
            var arr = t.GetComponents(type);
            return arr == null ? 0 : (int)arr.Length;
        }

        /// <summary>Look for the spinner motor script. An il2cpp wrapper reports its
        /// interop base class from GetType(), so the REAL il2cpp class name is used.</summary>
        static bool HasMotorScript(Transform t, Il2CppSystem.Type scriptType)
        {
            if (scriptType == null) return false;
            var arr = t.GetComponents(scriptType);
            if (arr == null) return false;

            foreach (var o in arr)
            {
                if (o == null) continue;
                var mb = Il2CppPool.Get<MonoBehaviour>(o.Pointer);
                if (mb == null) continue;
                if (Il2CppClassName(mb).EndsWith(MoverBehaviourName, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        static string Il2CppClassName(Il2CppObjectBase obj)
        {
            try
            {
                IntPtr cls = IL2CPP.il2cpp_object_get_class(obj.Pointer);
                string name = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(cls));
                string ns = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_namespace(cls));
                return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            }
            catch
            {
                return obj.GetType().Name;
            }
        }

        /// <summary>Verify baked snapshots. Drift = a motion source the classification
        /// rules missed: restore the constraint and keep it alive permanently
        /// (self-healing, never oscillates). Timer always advances; per-entry and
        /// whole-pass errors are contained and rate-limited.</summary>
        void Watchdog(float now)
        {
            float next = now + Mathf.Max(0.5f, _watchdogSeconds.Value);
            try
            {
                if (_baked.Count > 0)
                {
                    var stale = new List<IntPtr>();
                    foreach (var kv in _baked)
                    {
                        var s = kv.Value;
                        if (s.Broken || s.Pc.enabled) { stale.Add(kv.Key); continue; }

                        bool drifted;
                        try
                        {
                            drifted = s.Drifted(_posEps.Value, _rotEpsDeg.Value);
                        }
                        catch
                        {
                            drifted = true;   // cannot verify -> restore, never leave it unsafely baked
                        }
                        if (!drifted) continue;

                        s.Pc.enabled = true;
                        _keepLive[kv.Key] = s.Pc;
                        stale.Add(kv.Key);
                        _recovered++;
                        MelonLogger.Warning($"pose drift on a baked constraint, restored and kept: {s.Pc.transform.name}");
                    }
                    foreach (var p in stale) _baked.Remove(p);
                }
            }
            catch (Exception ex)
            {
                MaybeLogError("Watchdog failed", ex);
            }
            finally
            {
                _nextWatchdog = next;
            }
        }

        void ToggleBake()
        {
            _bakeOn = !_bakeOn;
            if (_bakeOn)
            {
                _rescanInterval = 0f;
                _nextRescan = Time.unscaledTime;
                MelonLogger.Msg("[F9] baking ON: rescanning.");
            }
            else
            {
                RestoreAll("F9");
            }
        }

        void RestoreAll(string why)
        {
            int n = 0;
            foreach (var kv in _baked)
            {
                var s = kv.Value;
                if (s.Broken) continue;
                try { s.Pc.enabled = true; n++; }
                catch (Exception ex) { MaybeLogError("restore failed", ex); }
            }
            _baked.Clear();
            _lastLoggedBaked = -1;
            _lastLoggedKept = -1;
            if (why != null)
                MelonLogger.Msg($"restored {n} baked constraints ({why}).");
        }

        void Report(float now)
        {
            if (now < _nextReport) return;
            _nextReport = now + ReportInterval;

            if (_dtCount > 0)
            {
                float avgMs = _dtSum / _dtCount * 1000f;
                MelonLogger.Msg($"baked {_baked.Count} / kept {_keepLive.Count} / recovered {_recovered} | frame avg {avgMs:F1} / max {_maxFrameMs:F1} ms | rescan max {_maxRescanMs:F1} ms (interval {_rescanInterval:F1}s)");
            }
            _dtSum = 0f;
            _dtCount = 0;
            _maxFrameMs = 0f;
            _maxRescanMs = 0f;
        }

        // Identical consecutive errors print at most once a minute instead of flooding.
        void MaybeLogError(string where, Exception ex)
        {
            string head = ex.GetType().Name + ": " + ex.Message;
            float now = Time.unscaledTime;
            if (head == _lastErrHead && now - _lastErrTime < 60f) return;
            _lastErrHead = head;
            _lastErrTime = now;
            MelonLogger.Error($"{where}: {ex}");
        }
    }
}
