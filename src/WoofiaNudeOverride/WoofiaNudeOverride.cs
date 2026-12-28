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

[assembly: MelonInfo(typeof(WoofiaNudeOverride.Core), "WoofiaNudeOverride", "0.21.0", "Blazetvrt")]
[assembly: MelonGame(null, null)]

namespace WoofiaNudeOverride
{
    public class Core : MelonMod
    {
        private static readonly Regex AssetName = new Regex(
            @"^(\d+)_(\d+)(?:_R(15|18))?_SkeletonData$",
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
        private float _nextScan;
        private bool _scanErrorLogged;

        private class HiddenGraphic
        {
            public SkeletonGraphic Graphic;
            public float Alpha;
            public float Since;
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
                description: "Also replace outfits other than the default one.");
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
            if (graphic == null || graphic.skeletonDataAsset == null)
                return;

            if (!TryParseClothed(graphic.skeletonDataAsset.name, out string id))
            {
                EnforceSkin(graphic.Skeleton, null);
                EnsureAnimating(graphic.AnimationState, graphic.Skeleton, graphic);
                return;
            }

            if (!_nudeAssets.TryGetValue(id, out var nude))
            {
                if (!_unavailable.Contains(id))
                    HideGraphic(graphic);
                StartLoad(id);
                return;
            }

            string face = graphic.Skeleton != null
                ? InferFace(graphic.Skeleton, graphic.Skeleton.Skin?.Name)
                : null;
            CaptureAnimation(graphic.AnimationState,
                out string animName, out float animTime, out bool animLoop);

            graphic.AnimationState?.ClearTracks();
            graphic.skeletonDataAsset = nude;
            graphic.initialSkinName = face ?? "";
            if (!string.IsNullOrEmpty(animName))
            {
                graphic.startingAnimation = animName;
                graphic.startingLoop = animLoop;
            }
            graphic.Initialize(true);
            graphic.freeze = false;
            graphic.UpdateMode = UpdateMode.FullUpdate;
            if (graphic.timeScale <= 0f)
                graphic.timeScale = 1f;
            EnforceSkin(graphic.Skeleton, face);
            if (graphic.AnimationState?.GetCurrent(0) == null)
                RestoreAnimation(graphic.AnimationState, graphic.Skeleton,
                    animName, animTime, animLoop);
            ForceEntry(graphic.AnimationState, animTime);

            UnhideGraphic(graphic);
        }

        private void HandleAnimation(SkeletonAnimation animation)
        {
            if (animation == null || animation.skeletonDataAsset == null)
                return;

            if (!TryParseClothed(animation.skeletonDataAsset.name, out string id))
            {
                EnforceSkin(animation.Skeleton, null);
                EnsureAnimating(animation.AnimationState, animation.Skeleton, animation);
                return;
            }

            if (!_nudeAssets.TryGetValue(id, out var nude))
            {
                StartLoad(id);
                return;
            }

            string face = animation.Skeleton != null
                ? InferFace(animation.Skeleton, animation.Skeleton.Skin?.Name)
                : null;
            CaptureAnimation(animation.AnimationState,
                out string animName, out float animTime, out bool animLoop);

            animation.AnimationState?.ClearTracks();
            animation.skeletonDataAsset = nude;
            animation.initialSkinName = face ?? "";
            if (!string.IsNullOrEmpty(animName))
                animation.AnimationName = animName;
            animation.loop = true;
            animation.Initialize(true);
            if (animation.timeScale <= 0f)
                animation.timeScale = 1f;
            animation.UpdateMode = UpdateMode.FullUpdate;
            EnforceSkin(animation.Skeleton, face);
            if (animation.AnimationState?.GetCurrent(0) == null)
                RestoreAnimation(animation.AnimationState, animation.Skeleton,
                    animName, animTime, animLoop);
            ForceEntry(animation.AnimationState, animTime);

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
            if (isNude || (outfit != 0 && !_allOutfits.Value))
                return false;
            characterId = match.Groups[1].Value;
            return true;
        }

        private static void CaptureAnimation(AnimationState state,
            out string name, out float time, out bool loop)
        {
            name = null;
            time = 0f;
            loop = true;
            var entry = state?.GetCurrent(0);
            if (entry?.Animation == null)
                return;
            name = entry.Animation.Name;
            time = entry.TrackTime;
            loop = entry.Loop;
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
                    name = skeleton.Data.Animations.Items[0].Name;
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

        private static void ForceEntry(AnimationState state, float time)
        {
            var entry = state?.GetCurrent(0);
            if (entry == null)
                return;
            entry.Loop = true;
            entry.MixDuration = 0f;
            entry.Alpha = 1f;
            if (entry.TimeScale <= 0f)
                entry.TimeScale = 1f;
            float duration = entry.Animation?.Duration ?? 0f;
            entry.TrackTime = duration > 0f ? time % duration : time;
        }

        private static void EnsureAnimating(AnimationState state, Skeleton skeleton,
            object component)
        {
            if (state == null || skeleton?.Data == null)
                return;
            if (state.TimeScale <= 0f)
                state.TimeScale = 1f;
            if (component is SkeletonGraphic graphicComponent)
            {
                graphicComponent.freeze = false;
                graphicComponent.UpdateMode = UpdateMode.FullUpdate;
            }
            else if (component is SkeletonAnimation animationComponent)
            {
                animationComponent.UpdateMode = UpdateMode.FullUpdate;
            }
            if (skeleton.Data.FindSkin("ErectOn") == null &&
                skeleton.Data.FindSkin("ErectOff") == null)
                return;
            var entry = state.GetCurrent(0);
            if (entry != null && !(entry.IsComplete && entry.Next == null))
                return;
            string name = null;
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
                name = skeleton.Data.Animations.Items[0].Name;
            if (name != null)
            {
                var restarted = state.SetAnimation(0, name, true);
                if (restarted != null)
                    restarted.MixDuration = 0f;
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

        private void EnforceSkin(Skeleton skeleton, string preferredFace)
        {
            if (skeleton?.Data == null)
                return;

            Skin erectOn = FindErectSkin(skeleton, true);
            Skin erectOff = FindErectSkin(skeleton, false);
            if (erectOn == null && erectOff == null)
                return;

            Skin wanted = _erect.Value ? erectOn : erectOff;
            if (wanted == null)
                return;

            string tag = _erect.Value ? "ErectOn" : "ErectOff";
            string current = skeleton.Skin?.Name;
            string faceName = preferredFace ?? InferFace(skeleton, current);
            string expected =
                $"WoofiaNudeOverride_{faceName ?? "NoFace"}_{tag}";
            if (current == expected)
                return;

            var combined = new Skin(expected);
            if (skeleton.Data.DefaultSkin != null)
                combined.AddSkin(skeleton.Data.DefaultSkin);
            foreach (var skin in skeleton.Data.Skins)
            {
                if (skin.Name != null &&
                    skin.Name.StartsWith("Face_",
                        StringComparison.OrdinalIgnoreCase))
                    combined.AddSkin(skin);
            }
            if (skeleton.Skin != null && current != null &&
                !current.StartsWith("Face_",
                    StringComparison.OrdinalIgnoreCase) &&
                !current.StartsWith("WoofiaNudeOverride_"))
                combined.AddSkin(skeleton.Skin);
            if (faceName != null)
            {
                Skin face = skeleton.Data.FindSkin(faceName);
                if (face != null)
                    combined.AddSkin(face);
            }
            combined.AddSkin(wanted);
            skeleton.SetSkin(combined);
            Skin opposite = _erect.Value ? erectOff : erectOn;
            if (opposite != null)
                ClearSkinEntries(skeleton, opposite);
            AttachSkinEntries(skeleton, wanted);
            ForceBonesActive(skeleton);
            if (faceName != null)
            {
                Skin faceSkin = skeleton.Data.FindSkin(faceName);
                if (faceSkin != null)
                    AttachSkinEntries(skeleton, faceSkin);
            }
        }

        private static void ClearSkinEntries(Skeleton skeleton, Skin skin)
        {
            var entries =
                new Il2CppSystem.Collections.Generic.List<Skin.SkinEntry>();
            for (int i = 0; i < skeleton.Slots.Count; i++)
            {
                entries.Clear();
                skin.GetAttachments(i, entries);
                if (entries.Count > 0)
                    skeleton.Slots.Items[i].Attachment = null;
            }
        }

        private static void ForceBonesActive(Skeleton skeleton)
        {
            foreach (var bone in skeleton.Bones)
            {
                try
                {
                    var type = bone.GetType();
                    var prop = type.GetProperty("Active");
                    if (prop != null && prop.CanRead)
                    {
                        if (prop.CanWrite)
                            prop.SetValue(bone, true);
                    }
                }
                catch
                {
                }
            }
        }

        private static void AttachSkinEntries(Skeleton skeleton, Skin skin)
        {
            var entries =
                new Il2CppSystem.Collections.Generic.List<Skin.SkinEntry>();
            for (int i = 0; i < skeleton.Slots.Count; i++)
            {
                entries.Clear();
                skin.GetAttachments(i, entries);
                for (int j = 0; j < entries.Count; j++)
                    skeleton.Slots.Items[i].Attachment = entries[j].Attachment;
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
