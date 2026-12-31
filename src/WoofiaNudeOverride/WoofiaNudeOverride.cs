using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using MelonLoader;
using Il2CppInterop.Runtime;
using Il2CppSpine;
using Il2CppSpine.Unity;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

[assembly: MelonInfo(typeof(WoofiaNudeOverride.Core), "WoofiaNudeOverride", "0.27.0", "Blazetvrt")]
[assembly: MelonGame(null, null)]

namespace WoofiaNudeOverride
{
    public class Core : MelonMod
    {
        private static readonly Regex AssetName = new Regex(
            @"^(\d+)_(\d+)(?:_(?:R(15|18)|dmm))?_SkeletonData$",
            RegexOptions.IgnoreCase);

        private MelonPreferences_Entry<bool> _enabled;
        private MelonPreferences_Entry<bool> _erect;
        private MelonPreferences_Entry<bool> _allOutfits;

        private readonly Dictionary<string, SkeletonDataAsset> _nudeAssets =
            new Dictionary<string, SkeletonDataAsset>();
        private readonly Dictionary<string, Queue<string>> _candidateKeys =
            new Dictionary<string, Queue<string>>();
        private readonly Dictionary<string, int> _loadCycles =
            new Dictionary<string, int>();
        private readonly Dictionary<string, float> _retryAt =
            new Dictionary<string, float>();
        private readonly List<PendingLoad> _pending = new List<PendingLoad>();
        private readonly HashSet<string> _unavailable = new HashSet<string>();
        private readonly Dictionary<int, HiddenGraphic> _hidden =
            new Dictionary<int, HiddenGraphic>();
        private readonly Dictionary<int, TrackedSpine> _tracked =
            new Dictionary<int, TrackedSpine>();
        private float _nextScan;
        private bool _scanErrorLogged;

        private class HiddenGraphic
        {
            public SkeletonGraphic Graphic;
            public float Alpha;
            public float Since;
        }

        private class TrackedSpine
        {
            public Behaviour Component;
            public float LastTrackTime;
            public float FrozenSince;
        }

        private class CapturedTrack
        {
            public int Index;
            public string Name;
            public float Time;
            public bool Loop;
            public float TimeScale;
            public float Alpha;
        }

        private class PendingLoad
        {
            public string CharacterId;
            public string Key;
            public AsyncOperationHandle<SkeletonDataAsset> Handle;
            public float StartedAt;
        }

        public override void OnInitializeMelon()
        {
            var category = MelonPreferences.CreateCategory("WoofiaNudeOverride");
            _enabled = category.CreateEntry("Enabled", true,
                description: "Replace clothed skins with the naked skin.");
            _erect = category.CreateEntry("Erect", false,
                description: "Erect instead of flaccid. F9 toggles in game.");
            _allOutfits = category.CreateEntry("AllOutfits", false,
                description: "Also replace 5-star splash art (_2) outfits.");
            MelonLogger.Msg(_enabled.Value
                ? $"Enabled, {(_erect.Value ? "erect" : "flaccid")} (F9 toggles)"
                : "Disabled in MelonPreferences");
        }

        public override void OnUpdate()
        {
            if (!_enabled.Value)
                return;

            if (Input.GetKeyDown(KeyCode.F9))
            {
                _erect.Value = !_erect.Value;
                MelonPreferences.Save();
                _nextScan = 0f;
                MelonLogger.Msg(_erect.Value ? "Erect" : "Flaccid");
            }

            try
            {
                ProcessPendingLoads();
                DriveTrackedSpines();
            }
            catch (Exception ex)
            {
                if (!_scanErrorLogged)
                {
                    _scanErrorLogged = true;
                    MelonLogger.Error($"Scan failed: {ex}");
                }
            }

            if (Time.realtimeSinceStartup < _nextScan)
                return;
            _nextScan = Time.realtimeSinceStartup + 0.05f;

            try
            {
                RestoreStaleHidden();
                foreach (var graphic in FindAll<SkeletonGraphic>())
                    HandleGraphic(graphic);
                foreach (var animation in FindAll<SkeletonAnimation>())
                    HandleAnimation(animation);
            }
            catch (Exception ex)
            {
                if (!_scanErrorLogged)
                {
                    _scanErrorLogged = true;
                    MelonLogger.Error($"Scan failed: {ex}");
                }
            }
        }

        private void HandleGraphic(SkeletonGraphic graphic)
        {
            if (graphic == null || !graphic.isActiveAndEnabled ||
                graphic.skeletonDataAsset == null)
                return;

            string assetName = graphic.skeletonDataAsset.name ?? "";
            if (!TryParseClothed(assetName, out string id))
            {
                if (EnforceSkin(graphic.Skeleton, null))
                    ApplyPose(graphic.AnimationState, graphic.Skeleton);
                TrackSpine(graphic, graphic.AnimationState, assetName);
                return;
            }

            if (!_nudeAssets.TryGetValue(id, out var nude))
            {
                if (!_unavailable.Contains(id))
                    HideGraphic(graphic);
                StartLoad(id);
                return;
            }

            if (nude.GetSkeletonData(true) == null)
                return;

            string face = graphic.Skeleton != null
                ? InferFace(graphic.Skeleton, graphic.Skeleton.Skin?.Name)
                : null;
            var tracks = CaptureTracks(graphic.AnimationState,
                out string animName, out float animTime, out bool animLoop);

            graphic.AnimationState?.ClearTracks();
            graphic.skeletonDataAsset = nude;
            graphic.initialSkinName = face ?? "";
            bool hasAnim = !string.IsNullOrEmpty(animName) &&
                nude.GetSkeletonData(true)?.FindAnimation(animName) != null;
            graphic.startingAnimation = hasAnim ? animName : "";
            if (hasAnim)
                graphic.startingLoop = animLoop;
            graphic.Initialize(true);
            graphic.freeze = false;
            graphic.UpdateMode = UpdateMode.FullUpdate;
            if (graphic.timeScale <= 0f)
                graphic.timeScale = 1f;
            EnforceSkin(graphic.Skeleton, face);
            RestoreTracks(graphic.AnimationState, graphic.Skeleton, tracks,
                animName, animTime, animLoop);
            ForceEntry(graphic.AnimationState, animTime, animLoop);
            ApplyPose(graphic.AnimationState, graphic.Skeleton);
            TrackSpine(graphic, graphic.AnimationState, nude.name);

            UnhideGraphic(graphic);
        }

        private void HandleAnimation(SkeletonAnimation animation)
        {
            if (animation == null || !animation.isActiveAndEnabled ||
                animation.skeletonDataAsset == null)
                return;

            string assetName = animation.skeletonDataAsset.name ?? "";
            if (!TryParseClothed(assetName, out string id))
            {
                if (EnforceSkin(animation.Skeleton, null))
                    ApplyPose(animation.AnimationState, animation.Skeleton);
                TrackSpine(animation, animation.AnimationState, assetName);
                return;
            }

            if (!_nudeAssets.TryGetValue(id, out var nude))
            {
                StartLoad(id);
                return;
            }

            if (nude.GetSkeletonData(true) == null)
                return;

            string face = animation.Skeleton != null
                ? InferFace(animation.Skeleton, animation.Skeleton.Skin?.Name)
                : null;
            var tracks = CaptureTracks(animation.AnimationState,
                out string animName, out float animTime, out bool animLoop);

            animation.AnimationState?.ClearTracks();
            animation.skeletonDataAsset = nude;
            animation.initialSkinName = face ?? "";
            bool hasAnim = !string.IsNullOrEmpty(animName) &&
                nude.GetSkeletonData(true)?.FindAnimation(animName) != null;
            animation.AnimationName = hasAnim ? animName : "";
            animation.loop = animLoop;
            animation.Initialize(true);
            if (animation.timeScale <= 0f)
                animation.timeScale = 1f;
            animation.UpdateMode = UpdateMode.FullUpdate;
            EnforceSkin(animation.Skeleton, face);
            RestoreTracks(animation.AnimationState, animation.Skeleton, tracks,
                animName, animTime, animLoop);
            ForceEntry(animation.AnimationState, animTime, animLoop);
            ApplyPose(animation.AnimationState, animation.Skeleton);
            TrackSpine(animation, animation.AnimationState, nude.name);
        }

        private bool TryParseClothed(string assetName, out string characterId)
        {
            characterId = null;
            var match = AssetName.Match(assetName ?? "");
            if (!match.Success)
                return false;
            int outfit = int.Parse(match.Groups[2].Value);
            string rating = match.Groups[3].Value;
            bool isNude = outfit == 1 && rating != "15";
            bool isSplashArt = outfit == 2;
            if (isNude || (isSplashArt && !_allOutfits.Value))
                return false;
            characterId = match.Groups[1].Value;
            return true;
        }

        private static List<CapturedTrack> CaptureTracks(AnimationState state,
            out string name, out float time, out bool loop)
        {
            name = null;
            time = 0f;
            loop = true;
            var list = new List<CapturedTrack>();
            if (state?.Tracks == null)
                return list;

            for (int i = 0; i < state.Tracks.Count; i++)
            {
                var entry = state.Tracks.Items[i];
                if (entry?.Animation == null)
                    continue;
                list.Add(new CapturedTrack
                {
                    Index = i,
                    Name = entry.Animation.Name,
                    Time = entry.TrackTime,
                    Loop = entry.Loop,
                    TimeScale = entry.TimeScale,
                    Alpha = entry.Alpha
                });
                if (i == 0)
                {
                    name = entry.Animation.Name;
                    time = entry.TrackTime;
                    loop = entry.Loop;
                }
            }
            return list;
        }

        private static void RestoreTracks(AnimationState state,
            Skeleton skeleton, List<CapturedTrack> tracks,
            string fallbackName, float fallbackTime, bool fallbackLoop)
        {
            if (state == null || skeleton?.Data == null)
                return;

            foreach (var tr in tracks)
            {
                if (tr.Index == 0)
                    continue;
                var anim = skeleton.Data.FindAnimation(tr.Name);
                if (anim == null)
                    continue;
                var e = state.SetAnimation(tr.Index, anim, tr.Loop);
                if (e != null)
                {
                    e.MixDuration = 0f;
                    float dur = anim.Duration;
                    e.TrackTime = dur > 0f ? tr.Time % dur : tr.Time;
                    e.TimeScale = tr.TimeScale > 0f ? tr.TimeScale : 1f;
                    e.Alpha = tr.Alpha;
                }
            }

            if (state.GetCurrent(0) == null)
                RestoreAnimation(state, skeleton,
                    fallbackName, fallbackTime, fallbackLoop);
        }

        private static void RestoreAnimation(AnimationState state, Skeleton skeleton,
            string name, float time, bool loop)
        {
            if (state == null || skeleton?.Data == null)
                return;
            if (name == null || skeleton.Data.FindAnimation(name) == null)
            {
                name = null;
                loop = true;
                time = 0f;
                foreach (var anim in skeleton.Data.Animations)
                {
                    if (anim.Name != null &&
                        anim.Name.IndexOf("idle",
                            StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        name = anim.Name;
                        break;
                    }
                }
                if (name == null && skeleton.Data.Animations.Count > 0)
                {
                    foreach (var anim in skeleton.Data.Animations)
                    {
                        string an = anim.Name ?? "";
                        if (an.IndexOf("hit", StringComparison.OrdinalIgnoreCase) < 0 &&
                            an.IndexOf("fx", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            name = an;
                            break;
                        }
                    }
                    if (name == null)
                        name = skeleton.Data.Animations.Items[0].Name;
                }
            }
            if (name == null)
                return;
            if (name.IndexOf("idle", StringComparison.OrdinalIgnoreCase) >= 0)
                loop = true;
            var entry = state.SetAnimation(0, name, loop);
            if (entry != null)
            {
                entry.MixDuration = 0f;
                entry.TrackTime = time;
            }
        }

        private static void ForceEntry(AnimationState state, float time, bool loop)
        {
            var entry = state?.GetCurrent(0);
            if (entry == null)
                return;
            bool isIdle = entry.Animation?.Name != null &&
                entry.Animation.Name.IndexOf("idle",
                    StringComparison.OrdinalIgnoreCase) >= 0;
            entry.Loop = loop || isIdle;
            entry.MixDuration = 0f;
            entry.Alpha = 1f;
            if (entry.TimeScale <= 0f)
                entry.TimeScale = 1f;
            float duration = entry.Animation?.Duration ?? 0f;
            entry.TrackTime = duration > 0f ? time % duration : time;
        }

        private static void ApplyPose(AnimationState state, Skeleton skeleton)
        {
            if (state == null || skeleton == null)
                return;
            try
            {
                state.Apply(skeleton);
                skeleton.UpdateWorldTransform();
            }
            catch
            {
            }
        }

        private void TrackSpine(Behaviour component, AnimationState state,
            string assetName)
        {
            if (component == null || state == null)
                return;
            if (!AssetName.IsMatch(assetName ?? ""))
                return;

            int id = component.GetInstanceID();
            float trackTime = state.GetCurrent(0)?.TrackTime ?? 0f;
            if (_tracked.TryGetValue(id, out var existing))
            {
                existing.Component = component;
                return;
            }
            _tracked[id] = new TrackedSpine
            {
                Component = component,
                LastTrackTime = trackTime,
                FrozenSince = Time.realtimeSinceStartup
            };
        }

        private void DriveTrackedSpines()
        {
            if (_tracked.Count == 0)
                return;

            float now = Time.realtimeSinceStartup;
            var toRemove = new List<int>();
            foreach (var pair in _tracked)
            {
                var t = pair.Value;
                if (t.Component == null || !t.Component.isActiveAndEnabled)
                {
                    toRemove.Add(pair.Key);
                    continue;
                }

                AnimationState state = null;
                Skeleton skeleton = null;
                SkeletonGraphic sg = t.Component as SkeletonGraphic;
                SkeletonAnimation sa = t.Component as SkeletonAnimation;
                if (sg != null)
                {
                    if (sg.freeze)
                        sg.freeze = false;
                    if (sg.UpdateMode != UpdateMode.FullUpdate)
                        sg.UpdateMode = UpdateMode.FullUpdate;
                    if (sg.timeScale <= 0f)
                        sg.timeScale = 1f;
                    state = sg.AnimationState;
                    skeleton = sg.Skeleton;
                }
                else if (sa != null)
                {
                    if (sa.UpdateMode != UpdateMode.FullUpdate)
                        sa.UpdateMode = UpdateMode.FullUpdate;
                    if (sa.timeScale <= 0f)
                        sa.timeScale = 1f;
                    state = sa.AnimationState;
                    skeleton = sa.Skeleton;
                }

                if (state == null || skeleton?.Data == null)
                {
                    toRemove.Add(pair.Key);
                    continue;
                }

                if (state.TimeScale <= 0f)
                    state.TimeScale = 1f;

                FixForeignAnimations(state, skeleton);

                var entry = state.GetCurrent(0);
                if (entry == null ||
                    (!entry.Loop && entry.IsComplete && entry.Next == null))
                {
                    RestoreAnimation(state, skeleton, null, 0f, true);
                    entry = state.GetCurrent(0);
                    if (entry != null)
                    {
                        t.LastTrackTime = entry.TrackTime;
                        t.FrozenSince = now;
                    }
                    continue;
                }

                if (entry.TimeScale <= 0f)
                    entry.TimeScale = 1f;
                entry.Alpha = 1f;

                if (Math.Abs(entry.TrackTime - t.LastTrackTime) > 0.0001f)
                {
                    t.LastTrackTime = entry.TrackTime;
                    t.FrozenSince = now;
                    continue;
                }

                if (now - t.FrozenSince < 0.1f)
                    continue;

                float dt = Time.deltaTime;
                if (dt <= 0f)
                    dt = Time.unscaledDeltaTime;
                if (dt <= 0f || dt > 0.1f)
                    dt = 0.016f;

                try
                {
                    state.Update(dt);
                    state.Apply(skeleton);
                    skeleton.UpdateWorldTransform();
                    if (sg != null)
                        sg.UpdateMesh();
                    t.LastTrackTime = entry.TrackTime;
                }
                catch
                {
                }
            }

            foreach (int id in toRemove)
                _tracked.Remove(id);
        }

        private readonly HashSet<string> _loggedForeign = new HashSet<string>();
        private static readonly Regex NumberedSkin = new Regex(
            @"^(.+)_(\d+)$", RegexOptions.Compiled);

        // The game caches Animation objects from the first SkeletonData it saw
        // (the clothed one) and reuses them when the character is shown again.
        // Those timelines point at bone/slot indices of the other skeleton, so
        // the nude model stops moving and random parts fade out. Swap any such
        // animation for the one with the same name from the skeleton's own data.
        private void FixForeignAnimations(AnimationState state, Skeleton skeleton)
        {
            var data = skeleton.Data;
            var tracks = state.Tracks;
            bool fixedAny = false;
            for (int ti = 0; ti < tracks.Count; ti++)
            {
                var te = tracks.Items[ti];
                if (te?.Animation == null)
                    continue;
                string name = te.Animation.Name;
                var own = data.FindAnimation(name);
                bool mixingForeign = false;
                for (var from = te.MixingFrom; from != null; from = from.MixingFrom)
                {
                    var fromOwn = from.Animation != null
                        ? data.FindAnimation(from.Animation.Name) : null;
                    if (from.Animation != null &&
                        (fromOwn == null || fromOwn.Pointer != from.Animation.Pointer))
                        mixingForeign = true;
                }
                if (own != null && own.Pointer == te.Animation.Pointer &&
                    !mixingForeign)
                    continue;
                fixedAny = true;

                if (_loggedForeign.Add($"{data.Name}:{ti}:{name}"))
                    MelonLogger.Msg(
                        $"[Fix] foreign animation '{name}' on track {ti}, " +
                        (own != null ? "replacing with own" : "clearing"));

                if (own == null)
                {
                    if (ti == 0)
                        RestoreAnimation(state, skeleton, null, 0f, true);
                    else
                        state.ClearTrack(ti);
                    continue;
                }

                float trackTime = te.TrackTime;
                bool loop = te.Loop;
                float timeScale = te.TimeScale;
                var replaced = state.SetAnimation(ti, own, loop);
                if (replaced != null)
                {
                    replaced.MixDuration = 0f;
                    replaced.TrackTime = trackTime;
                    replaced.TimeScale = timeScale > 0f ? timeScale : 1f;
                }
            }

            if (fixedAny)
            {
                // Foreign colour/attachment timelines may have left slots
                // half transparent or hidden; go back to the setup pose.
                skeleton.SetSlotsToSetupPose();
                Skin erectOn = FindErectSkin(skeleton, true);
                Skin erectOff = FindErectSkin(skeleton, false);
                Skin wanted = _erect.Value ? erectOn : erectOff;
                Skin opposite = _erect.Value ? erectOff : erectOn;
                if (wanted != null && opposite != null)
                    ClearDuplicateOppositeSlots(skeleton, wanted, opposite);
                ApplyPose(state, skeleton);
            }
        }

        private void HideGraphic(SkeletonGraphic graphic)
        {
            int key = graphic.GetInstanceID();
            if (_hidden.ContainsKey(key))
                return;
            var color = graphic.color;
            _hidden[key] = new HiddenGraphic
            {
                Graphic = graphic,
                Alpha = color.a,
                Since = Time.realtimeSinceStartup
            };
            graphic.color = new Color(color.r, color.g, color.b, 0f);
        }

        private void UnhideGraphic(SkeletonGraphic graphic)
        {
            int key = graphic.GetInstanceID();
            if (!_hidden.TryGetValue(key, out var hidden))
                return;
            _hidden.Remove(key);
            var color = graphic.color;
            graphic.color = new Color(color.r, color.g, color.b, hidden.Alpha);
        }

        private void RestoreStaleHidden()
        {
            var stale = new List<int>();
            foreach (var pair in _hidden)
            {
                if (pair.Value.Graphic == null ||
                    Time.realtimeSinceStartup - pair.Value.Since > 4f)
                    stale.Add(pair.Key);
            }
            foreach (int key in stale)
            {
                var hidden = _hidden[key];
                _hidden.Remove(key);
                if (hidden.Graphic == null)
                    continue;
                var color = hidden.Graphic.color;
                hidden.Graphic.color =
                    new Color(color.r, color.g, color.b, hidden.Alpha);
            }
        }

        private void StartLoad(string characterId)
        {
            if (_nudeAssets.ContainsKey(characterId) ||
                _pending.Exists(p => p.CharacterId == characterId))
                return;
            if (_retryAt.TryGetValue(characterId, out float retryAt) &&
                Time.realtimeSinceStartup < retryAt)
                return;

            foreach (var asset in FindAll<SkeletonDataAsset>())
            {
                var match = AssetName.Match(asset.name ?? "");
                if (match.Success && match.Groups[1].Value == characterId &&
                    match.Groups[2].Value == "1" && match.Groups[3].Value != "15")
                {
                    _nudeAssets[characterId] = asset;
                    return;
                }
            }

            if (!_candidateKeys.TryGetValue(characterId, out var queue) ||
                queue.Count == 0)
            {
                int cycles = _loadCycles.TryGetValue(characterId, out int c) ? c : 0;
                if (queue != null && cycles >= 3)
                {
                    if (_unavailable.Add(characterId))
                        MelonLogger.Warning(
                            $"No naked asset for {characterId}, leaving clothed");
                    return;
                }
                _loadCycles[characterId] = cycles + 1;
                queue = new Queue<string>(BuildCandidateKeys(characterId));
                _candidateKeys[characterId] = queue;
            }

            while (queue.Count > 0)
            {
                string key = queue.Dequeue();
                try
                {
                    var handle = Addressables.LoadAssetAsync<SkeletonDataAsset>(key);
                    _pending.Add(new PendingLoad
                    {
                        CharacterId = characterId,
                        Key = key,
                        Handle = handle,
                        StartedAt = Time.realtimeSinceStartup
                    });
                    return;
                }
                catch
                {
                }
            }

            _retryAt[characterId] = Time.realtimeSinceStartup + 20f;
        }

        private void ProcessPendingLoads()
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var pending = _pending[i];
                bool timedOut = Time.realtimeSinceStartup - pending.StartedAt > 30f;
                if (!pending.Handle.IsDone && !timedOut)
                    continue;

                _pending.RemoveAt(i);
                if (!timedOut &&
                    pending.Handle.Status == AsyncOperationStatus.Succeeded &&
                    pending.Handle.Result != null)
                {
                    _nudeAssets[pending.CharacterId] = pending.Handle.Result;
                    _nextScan = 0f;
                }
                else
                {
                    _retryAt.Remove(pending.CharacterId);
                    StartLoad(pending.CharacterId);
                }
            }
        }

        private static List<string> BuildCandidateKeys(string characterId)
        {
            return new List<string>
            {
                $"{characterId}_1_SkeletonData",
                $"{characterId}_1_R18_SkeletonData",
                $"Assets/01.Art/Spine_Character/Asset/{characterId}_1_SkeletonData.asset",
                $"{characterId}_1",
                $"spine_character_{characterId}_1-r18",
                $"spine_character_{characterId}_1"
            };
        }

        private static List<T> FindAll<T>() where T : UnityEngine.Object
        {
            var result = new List<T>();
            foreach (var obj in Resources.FindObjectsOfTypeAll(Il2CppType.Of<T>()))
            {
                var cast = obj.TryCast<T>();
                if (cast != null)
                    result.Add(cast);
            }
            return result;
        }

        private bool EnforceSkin(Skeleton skeleton, string preferredFace)
        {
            if (skeleton?.Data == null)
                return false;

            Skin erectOn = FindErectSkin(skeleton, true);
            Skin erectOff = FindErectSkin(skeleton, false);
            if (erectOn == null && erectOff == null)
                return false;

            Skin wanted = _erect.Value ? erectOn : erectOff;
            if (wanted == null)
                return false;
            Skin opposite = _erect.Value ? erectOff : erectOn;

            string tag = _erect.Value ? "ErectOn" : "ErectOff";
            string current = skeleton.Skin?.Name;
            string faceName = preferredFace ?? InferFace(skeleton, current);
            string expected =
                $"WoofiaNudeOverride_{faceName ?? "NoFace"}_{tag}";
            if (current == expected)
                return false;

            var combined = new Skin(expected);
            if (skeleton.Data.DefaultSkin != null)
                combined.AddSkin(skeleton.Data.DefaultSkin);
            if (faceName != null)
            {
                Skin face = skeleton.Data.FindSkin(faceName);
                if (face != null)
                    combined.AddSkin(face);
            }
            AddExtraSkins(combined, skeleton, faceName);
            combined.AddSkin(wanted);
            skeleton.SetSkin(combined);
            skeleton.SetSlotsToSetupPose();
            if (opposite != null)
                ClearDuplicateOppositeSlots(skeleton, wanted, opposite);
            return true;
        }

        private void AddExtraSkins(Skin combined, Skeleton skeleton,
            string faceName)
        {
            string faceDigits = null;
            if (faceName != null)
            {
                var fm = NumberedSkin.Match(faceName);
                if (fm.Success)
                    faceDigits = fm.Groups[2].Value;
            }

            var grouped = new Dictionary<string, List<Skin>>(
                StringComparer.OrdinalIgnoreCase);
            var extras = new List<string>();

            foreach (var skin in skeleton.Data.Skins)
            {
                string sname = skin.Name;
                if (string.IsNullOrEmpty(sname) ||
                    sname.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                    sname.Equals("MixSkin", StringComparison.OrdinalIgnoreCase) ||
                    sname.StartsWith("Face_", StringComparison.OrdinalIgnoreCase) ||
                    sname.StartsWith("WoofiaNudeOverride_", StringComparison.OrdinalIgnoreCase) ||
                    sname.IndexOf("erect", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                var m = NumberedSkin.Match(sname);
                if (!m.Success)
                {
                    combined.AddSkin(skin);
                    extras.Add(sname);
                    continue;
                }

                string prefix = m.Groups[1].Value;
                if (!grouped.TryGetValue(prefix, out var list))
                {
                    list = new List<Skin>();
                    grouped[prefix] = list;
                }
                list.Add(skin);
            }

            foreach (var pair in grouped)
            {
                Skin chosen = null;
                if (faceDigits != null)
                {
                    foreach (var s in pair.Value)
                    {
                        if (s.Name.EndsWith("_" + faceDigits,
                            StringComparison.Ordinal))
                        {
                            chosen = s;
                            break;
                        }
                    }
                }
                if (chosen == null && pair.Value.Count > 0)
                    chosen = pair.Value[0];
                if (chosen != null)
                {
                    combined.AddSkin(chosen);
                    extras.Add(chosen.Name);
                }
            }

            if (extras.Count > 0 &&
                _loggedForeign.Add($"extras:{extras[0]}:{skeleton.Data.Skins.Count}"))
            {
                var allSkins = new List<string>();
                foreach (var s in skeleton.Data.Skins)
                    allSkins.Add(s.Name ?? "null");
                MelonLogger.Msg(
                    $"[ExtraSkins] chosen=[{string.Join(", ", extras)}] " +
                    $"all=[{string.Join(", ", allSkins)}]");
            }
        }

        private static void ClearDuplicateOppositeSlots(Skeleton skeleton,
            Skin wanted, Skin opposite)
        {
            var wantedEntries =
                new Il2CppSystem.Collections.Generic.List<Skin.SkinEntry>();
            var oppEntries =
                new Il2CppSystem.Collections.Generic.List<Skin.SkinEntry>();
            for (int i = 0; i < skeleton.Slots.Count; i++)
            {
                string attached = skeleton.Slots.Items[i].Attachment?.Name;
                if (attached == null)
                    continue;
                wantedEntries.Clear();
                wanted.GetAttachments(i, wantedEntries);
                if (wantedEntries.Count > 0)
                    continue;
                oppEntries.Clear();
                opposite.GetAttachments(i, oppEntries);
                for (int j = 0; j < oppEntries.Count; j++)
                {
                    if (oppEntries[j].Attachment?.Name == attached)
                    {
                        skeleton.Slots.Items[i].Attachment = null;
                        break;
                    }
                }
            }
        }

        private static Skin FindErectSkin(Skeleton skeleton, bool wantOn)
        {
            foreach (var skin in skeleton.Data.Skins)
            {
                string name = (skin.Name ?? "").ToLowerInvariant();
                if (!name.Contains("erect"))
                    continue;
                bool isOn = name.Contains("on") || name.Contains("hard");
                bool isOff = name.Contains("off") || name.Contains("soft");
                if (wantOn && isOn && !isOff)
                    return skin;
                if (!wantOn && isOff)
                    return skin;
            }
            return null;
        }

        private static string InferFace(Skeleton skeleton, string currentSkin)
        {
            if (currentSkin != null &&
                currentSkin.StartsWith("Face_", StringComparison.OrdinalIgnoreCase))
                return currentSkin;

            if (currentSkin != null &&
                currentSkin.StartsWith("WoofiaNudeOverride_Face_"))
            {
                string rest = currentSkin.Substring("WoofiaNudeOverride_".Length);
                int cut = rest.LastIndexOf('_');
                if (cut > 0)
                    return rest.Substring(0, cut);
            }

            foreach (var slot in skeleton.Slots)
            {
                string name = slot.Attachment?.Name;
                if (name == null)
                    continue;
                int idx = name.LastIndexOf("_F", StringComparison.Ordinal);
                if (idx >= 0 && idx + 2 < name.Length &&
                    char.IsDigit(name[idx + 2]) &&
                    (name.StartsWith("Eyes_") || name.StartsWith("V_") ||
                     name.StartsWith("Ear_light_")))
                    return $"Face_{name[idx + 2] - '0':00}";
            }

            foreach (var skin in skeleton.Data.Skins)
                if (skin.Name != null &&
                    skin.Name.StartsWith("Face_", StringComparison.OrdinalIgnoreCase))
                    return skin.Name;
            return null;
        }
    }
}
