using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

using static UnityEngine.Object;

namespace ranhai613.NDMFExtensions
{
    internal static class BlendshapeAnimationSyncProcessor
    {
        private sealed class SourceHierarchy
        {
            internal readonly Dictionary<Transform, (Transform parent, Matrix4x4 parentToAvatar,
                HashSet<Transform> ancestors)> Targets = new();
        }

        internal static void Preprocess(BuildContext context, RNEBlendshapeAnimationSync component)
        {
            var uniqueClips = new HashSet<AnimationClip>(component.Bindings
                .Where(binding => binding.SyncClip != null)
                .Select(binding => binding.SyncClip));

            var proxies = component.GetComponents<RNEBlendshapeAnimationSyncMotionProxy>();

            foreach (var proxy in proxies)
            {
                proxy.hideFlags = HideFlags.HideInInspector;

                if (proxy.SourceClip == null || !uniqueClips.Contains(proxy.SourceClip))
                {
                    DestroyImmediate(proxy);
                }
            }

            foreach (var clip in uniqueClips)
            {
                var root = context.AvatarRootTransform;
                var targets = context.GetState<SourceHierarchy>().Targets;
                foreach (var path in AnimationUtility.GetCurveBindings(clip)
                    .Where(binding => binding.type == typeof(Transform)).Select(binding => binding.path).Distinct())
                {
                    var target = string.IsNullOrEmpty(path) ? root : root.Find(path);
                    if (target == null || target == root || targets.ContainsKey(target)) continue;

                    var parent = target.parent;
                    var ancestors = new HashSet<Transform>();
                    for (var ancestor = parent; ancestor != null; ancestor = ancestor.parent)
                        ancestors.Add(ancestor);
                    targets.Add(target, (parent, root.worldToLocalMatrix * parent.localToWorldMatrix, ancestors));
                }

                if (GetMotionProxy(component, clip) != null) continue;

                var proxy = component.gameObject.AddComponent<RNEBlendshapeAnimationSyncMotionProxy>();
                proxy.hideFlags = HideFlags.HideInInspector;
                proxy.SourceClip = clip;
                proxy.CurrentMotion = null;
            }
        }

        private static RNEBlendshapeAnimationSyncMotionProxy GetMotionProxy(RNEBlendshapeAnimationSync component, AnimationClip clip)
        {
            return component.GetComponents<RNEBlendshapeAnimationSyncMotionProxy>()
                .FirstOrDefault(proxy => proxy.SourceClip == clip);
        }

        internal static void Apply(BuildContext context, RNEBlendshapeAnimationSync[] components,
            RNESkinnedMeshConstraint[] constraints)
        {
            if (components.Length == 0 && constraints.Length == 0) return;

            var asc = context.Extension<AnimatorServicesContext>();
            var corrections = CollectCorrections(context, asc, components);
            var constraintPaths = new HashSet<string>();
            var initializeConstraints = new List<Action>();
            SkinnedMeshConstraintBuilder.Build(context, asc, constraints, (renderer, shape, binding, curve) =>
            {
                GetCorrection(asc, corrections, renderer, shape).TransformClip.SetFloatCurve(binding, curve);
                constraintPaths.Add(binding.path);
            }, initializeConstraints);
            RemoveConflictingOverrides(asc, context.AvatarRootObject, corrections.Values);
            foreach (var key in corrections.Where(entry => !entry.Value.TransformClip.GetFloatCurveBindings().Any() &&
                !PropertyBindings(entry.Value.OverrideClip).Any()).Select(entry => entry.Key).ToList())
                corrections.Remove(key);
            if (corrections.Count == 0)
            {
                foreach (var initialize in initializeConstraints) initialize();
                return;
            }

            if (!asc.ControllerContext.Controllers.TryGetValue(VRCAvatarDescriptor.AnimLayerType.FX, out var fx) ||
                fx == null)
            {
                BakeInitialPose(asc, corrections.Values);
                BakeInitialOverrides(asc, corrections.Values);
                foreach (var initialize in initializeConstraints) initialize();
                return;
            }

            // Walk the FX graph, including Blend Tree children and existing synced motion overrides.
            var fxClips = fx.AllReachableNodes().OfType<VirtualClip>().Where(clip => !clip.IsMarkerClip).ToList();
            var animatedTransforms = new HashSet<(string path, string property)>();
            foreach (var clip in fxClips)
            {
                foreach (var binding in clip.GetFloatCurveBindings())
                {
                    if (binding.type == typeof(Transform))
                        animatedTransforms.Add(TransformProperty(binding));

                    if (binding.type != typeof(SkinnedMeshRenderer)) continue;

                    var target = asc.ObjectPathRemapper.GetObjectForPath(binding.path);
                    if (target == null || !corrections.TryGetValue((target, binding.propertyName), out var correction))
                        continue;

                    var curve = clip.GetFloatCurve(binding);
                    if (curve == null || curve.length == 0) continue;
                    correction.Inputs.Add((clip, binding, curve));
                }
            }

            var otherClips = asc.ControllerContext.Controllers
                .Where(entry => entry.Key is VRCAvatarDescriptor.AnimLayerType && entry.Value != fx)
                .SelectMany(entry => entry.Value.AllReachableNodes().OfType<VirtualClip>())
                .Distinct();
            foreach (var clip in otherClips)
            {
                foreach (var binding in clip.GetFloatCurveBindings())
                {
                    if (binding.type == typeof(Transform))
                        animatedTransforms.Add(TransformProperty(binding));

                    if (binding.type != typeof(SkinnedMeshRenderer)) continue;

                    var target = asc.ObjectPathRemapper.GetObjectForPath(binding.path);
                    if (target != null && corrections.TryGetValue((target, binding.propertyName), out var correction))
                        correction.HasOtherControllerInput = true;
                }
            }

            var usedParameters = asc.ControllerContext.Controllers.Values
                .SelectMany(controller => controller.Parameters.Keys).ToHashSet();
            var parameterIndex = 0;
            var referencePose = VirtualClip.Create("BlendShape Sync Reference Pose");
            var outputs = new List<(Correction correction, string parameter, string propertyTime)>();

            // Static corrections become part of the base pose before the runtime reference is captured.
            BakeInitialPose(asc, corrections.Values.Where(c => c.Inputs.Count == 0 || c.HasOtherControllerInput));
            foreach (var correction in corrections.Values)
            {
                if (correction.Inputs.Count == 0) continue;
                if (correction.HasOtherControllerInput)
                {
                    Debug.LogWarning(
                        $"[RNE Blendshape Animation Sync] {correction.Name} is animated outside FX. Only its initial pose was applied.",
                        correction.Renderer);
                    continue;
                }

                var parameter = AllocateParameter();
                var propertyTime = correction.OverrideClip.GetObjectCurveBindings().Any()
                    ? AllocateParameter()
                    : parameter;

                outputs.Add((correction, parameter, propertyTime));
                AddReferencePoseCurves(asc, referencePose, correction.TransformClip, animatedTransforms);
                foreach (var (clip, binding, curve) in correction.Inputs)
                {
                    WriteParameterCurve(clip, parameter, curve, 1f);
                    if (propertyTime != parameter)
                        WriteParameterCurve(clip, propertyTime, curve, PropertyTimeScale(correction.OverrideClip));
                    clip.SetFloatCurve(binding, null);
                }
            }

            if (referencePose.GetFloatCurveBindings().Any())
                AddOutputLayer(fx, referencePose.Name, referencePose, AnimatorLayerBlendingMode.Override,
                    CreateOutputMask(asc, referencePose.GetFloatCurveBindings()));

            foreach (var (correction, parameter, propertyTime) in outputs)
                AddOutputLayers(asc, fx, correction, parameter, propertyTime);

            // An explicit FX mask must also allow the newly generated bone children.
            var baseMask = fx.Layers.FirstOrDefault()?.AvatarMask;
            if (baseMask != null && constraintPaths.Count > 0)
            {
                var paths = outputs.SelectMany(output => output.correction.TransformClip.GetFloatCurveBindings())
                    .Select(binding => binding.path).Where(constraintPaths.Contains).Distinct();
                baseMask.Elements = baseMask.Elements.SetItems(paths.Select(path => new KeyValuePair<string, float>(path, 1f)));
            }

            // The generated reference layer supplies the pre-bake base during playback, so the
            // runtime corrections can still blend from weight zero without adding the initial pose twice.
            BakeInitialPose(asc, outputs.Select(output => output.correction));
            BakeInitialOverrides(asc, corrections.Values);
            foreach (var initialize in initializeConstraints) initialize();

            string AllocateParameter()
            {
                string name;
                do
                {
                    name = $"__RNE_BlendShapeAnimationSync_{parameterIndex++}";
                } while (!usedParameters.Add(name));
                return name;
            }
        }

        private static void WriteParameterCurve(VirtualClip clip, string parameter, AnimationCurve source, float timeScale)
        {
            var keys = source.keys;
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i].value = keys[i].value / 100f * timeScale;
                keys[i].inTangent = keys[i].inTangent / 100f * timeScale;
                keys[i].outTangent = keys[i].outTangent / 100f * timeScale;
            }
            clip.SetFloatCurve("", typeof(Animator), parameter, new AnimationCurve(keys)
            {
                preWrapMode = source.preWrapMode,
                postWrapMode = source.postWrapMode
            });
        }

        // Unity extends a clip through the frame after its last object-reference key.
        // All property curves are padded to 1 second, but that final reference is held for one extra frame.
        private static float PropertyTimeScale(VirtualClip clip) => 1f / (1f + 1f / clip.FrameRate);

        private static void BakeInitialPose(AnimatorServicesContext asc, IEnumerable<Correction> corrections)
        {
            var poses = corrections.Where(correction => correction.TransformClip.GetFloatCurveBindings().Any())
                .Select(correction => (
                    correction.TransformClip,
                    weight: Mathf.Clamp01(correction.Renderer.GetBlendShapeWeight(correction.ShapeIndex) / 100f)))
                .Where(pose => pose.weight > 0f)
                .ToList();
            if (poses.Count == 0) return;

            var layers = poses.Select(pose => pose.TransformClip.GetFloatCurveBindings()
                .Select(binding => (
                    target: asc.ObjectPathRemapper.GetObjectForPath(binding.path)?.transform,
                    binding,
                    curve: pose.TransformClip.GetFloatCurve(binding)))
                .Where(track => track.target != null)).ToArray();
            using var sampler = new BlendShapePoseSampler(layers);
            sampler.Sample(poses.Select(pose => pose.weight).ToArray());

            foreach (var (target, sampled) in sampler.Targets)
            {
                target.SetLocalPositionAndRotation(sampled.localPosition, sampled.localRotation);
                target.localScale = sampled.localScale;
            }
        }

        private static Dictionary<(GameObject target, string property), Correction> CollectCorrections(
            BuildContext context, AnimatorServicesContext asc, RNEBlendshapeAnimationSync[] components)
        {
            var corrections = new Dictionary<(GameObject target, string property), Correction>();
            var avatarRoot = context.AvatarRootTransform;
            var sourceHierarchy = context.GetState<SourceHierarchy>().Targets;
            var physBones = avatarRoot.GetComponentsInChildren<VRCPhysBone>(true)
                .ToLookup(physBone => physBone.rootTransform != null ? physBone.rootTransform : physBone.transform);
            foreach (var component in components)
            {
                foreach (var configured in component.Bindings)
                {
                    var renderer = configured.ReferenceMesh;
                    if (renderer == null || renderer.sharedMesh == null || configured.SyncClip == null ||
                        string.IsNullOrEmpty(configured.Blendshape)) continue;

                    var target = renderer.gameObject;
                    if (!target.transform.IsChildOf(avatarRoot)) continue;
                    var shapeIndex = renderer.sharedMesh.GetBlendShapeIndex(configured.Blendshape);
                    if (shapeIndex < 0) continue;

                    var proxy = GetMotionProxy(component, configured.SyncClip);
                    var syncClip = proxy != null ? asc.ControllerContext.GetVirtualizedMotion(proxy) as VirtualClip : null;
                    if (syncClip == null || syncClip.IsMarkerClip) continue;

                    var curves = syncClip.GetFloatCurveBindings()
                        .Select(binding => (binding, curve: syncClip.GetFloatCurve(binding)))
                        .Where(entry => entry.curve != null && entry.curve.length > 0)
                        .ToList();
                    var objectCurves = syncClip.GetObjectCurveBindings()
                        .Select(binding => (binding, curve: syncClip.GetObjectCurve(binding)))
                        .Where(entry => entry.curve != null && entry.curve.Length > 0)
                        .ToList();
                    if (curves.Count == 0 && objectCurves.Count == 0)
                    {
                        Debug.LogWarning(
                            $"[RNE Blendshape Animation Sync] {configured.SyncClip.name} has no property curves.",
                            component);
                        continue;
                    }

                    var correction = GetCorrection(asc, corrections, renderer, shapeIndex);
                    var duration = configured.SyncClip.length;
                    foreach (var (binding, curve) in curves.Where(entry => entry.binding.type != typeof(Transform)))
                        correction.OverrideClip.SetFloatCurve(binding, NormalizePoseCurve(curve!, duration));
                    foreach (var tracks in curves.Where(entry => entry.binding.type == typeof(Transform))
                        .GroupBy(entry => entry.binding.path))
                    {
                        var animatedTarget = asc.ObjectPathRemapper.GetObjectForPath(tracks.Key)?.transform;
                        var positions = new AnimationCurve[3];
                        var reparented = false;
                        var parentConversion = Matrix4x4.identity;
                        if (animatedTarget != null && sourceHierarchy.TryGetValue(animatedTarget, out var source))
                        {
                            ExcludeFromNewPhysBones(animatedTarget, avatarRoot, source.ancestors, physBones);
                            var newParent = animatedTarget.parent;
                            reparented = newParent != null && newParent != source.parent;
                            if (reparented)
                                parentConversion = newParent.worldToLocalMatrix * avatarRoot.localToWorldMatrix *
                                    source.parentToAvatar;
                        }

                        foreach (var (binding, curve) in tracks)
                        {
                            var normalized = NormalizePoseCurve(curve!, duration);
                            var property = binding.propertyName;
                            if (reparented && property.StartsWith("m_LocalPosition.", StringComparison.Ordinal) &&
                                property.Length == "m_LocalPosition.x".Length)
                            {
                                var axis = "xyz".IndexOf(property[property.Length - 1]);
                                if (axis >= 0)
                                {
                                    positions[axis] = normalized;
                                    continue;
                                }
                            }
                            correction.TransformClip.SetFloatCurve(binding, normalized);
                        }

                        if (!positions.Any(curve => curve != null)) continue;
                        var converted = ConvertPositionCurves(positions, parentConversion, duration * syncClip.FrameRate);
                        for (var axis = 0; axis < 3; axis++)
                        {
                            correction.TransformClip.SetFloatCurve(tracks.Key, typeof(Transform),
                                "m_LocalPosition." + "xyz"[axis], converted[axis]);
                        }
                    }
                    foreach (var (binding, curve) in objectCurves)
                        correction.OverrideClip.SetObjectCurve(binding, NormalizeObjectCurve(curve!, duration));
                }
            }

            return corrections;
        }

        private static void ExcludeFromNewPhysBones(Transform target, Transform avatarRoot,
            HashSet<Transform> originalAncestors, ILookup<Transform, VRCPhysBone> physBones)
        {
            for (var ancestor = target.parent; ancestor != null; ancestor = ancestor.parent)
            {
                if (!originalAncestors.Contains(ancestor))
                {
                    foreach (var physBone in physBones[ancestor])
                    {
                        physBone.ignoreTransforms ??= new List<Transform>();
                        if (!physBone.ignoreTransforms.Any(ignored => ignored != null && target.IsChildOf(ignored)))
                            physBone.ignoreTransforms.Add(target);
                    }
                }

                if (ancestor == avatarRoot) break;
            }
        }

        private static AnimationCurve[] ConvertPositionCurves(AnimationCurve[] curves, Matrix4x4 conversion,
            float sourceFrameCount)
        {
            // Only displacement from the first key is used by additive playback.
            // Parent translation therefore cancels, and unkeyed source axes contribute zero.
            var axes = curves.Select(curve => curve?.keys).ToArray();
            var template = axes.First(keys => keys != null);
            var result = new[] { new AnimationCurve(), new AnimationCurve(), new AnimationCurve() };

            // Compatible cubic curves can be transformed exactly, including their tangents.
            if (axes.All(keys => keys == null || (keys.Length == template.Length &&
                keys.Zip(template, (a, b) => a.time == b.time && a.weightedMode == b.weightedMode &&
                    a.inWeight == b.inWeight && a.outWeight == b.outWeight &&
                    !float.IsInfinity(a.inTangent) && !float.IsInfinity(a.outTangent)).All(matches => matches))))
            {
                var values = new Keyframe[3][];
                for (var axis = 0; axis < 3; axis++) values[axis] = new Keyframe[template.Length];
                for (var i = 0; i < template.Length; i++)
                {
                    var value = conversion.MultiplyVector(ReadKey(i, key => key.value));
                    var incoming = conversion.MultiplyVector(ReadKey(i, key => key.inTangent));
                    var outgoing = conversion.MultiplyVector(ReadKey(i, key => key.outTangent));
                    for (var axis = 0; axis < 3; axis++)
                    {
                        var key = template[i];
                        key.value = value[axis];
                        key.inTangent = incoming[axis];
                        key.outTangent = outgoing[axis];
                        values[axis][i] = key;
                    }
                }

                for (var axis = 0; axis < 3; axis++) result[axis].keys = values[axis];
                return result;
            }

            // Different key times or weighted tangents can require resampling to combine the axes.
            var sampleCount = Mathf.Clamp(Mathf.CeilToInt(2f * sourceFrameCount), 60, 4096);
            var times = new SortedSet<float>(Enumerable.Range(0, sampleCount + 1)
                .Select(frame => (float)frame / sampleCount));
            foreach (var keys in axes.Where(keys => keys != null))
            {
                for (var i = 0; i < keys.Length; i++)
                {
                    var time = keys[i].time;
                    times.Add(time);
                    if (i > 0 && (float.IsInfinity(keys[i - 1].outTangent) || float.IsInfinity(keys[i].inTangent)))
                        times.Add(time - Mathf.Min(0.00001f, (time - keys[i - 1].time) * 0.5f));
                }
            }

            var samples = times.Select(time => conversion.MultiplyVector(new Vector3(
                curves[0]?.Evaluate(time) ?? 0f, curves[1]?.Evaluate(time) ?? 0f,
                curves[2]?.Evaluate(time) ?? 0f))).ToArray();
            var sampleTimes = times.ToArray();
            for (var axis = 0; axis < 3; axis++)
            {
                var keys = new Keyframe[samples.Length];
                var incoming = 0f;
                for (var i = 0; i < keys.Length; i++)
                {
                    var value = samples[i][axis];
                    var outgoing = i + 1 < keys.Length
                        ? (samples[i + 1][axis] - value) / (sampleTimes[i + 1] - sampleTimes[i])
                        : 0f;
                    keys[i] = new Keyframe(sampleTimes[i], value, incoming, outgoing);
                    incoming = outgoing;
                }
                result[axis].keys = keys;
            }
            return result;

            Vector3 ReadKey(int index, Func<Keyframe, float> selector) => new(
                axes[0] == null ? 0f : selector(axes[0][index]),
                axes[1] == null ? 0f : selector(axes[1][index]),
                axes[2] == null ? 0f : selector(axes[2][index]));
        }

        private static Correction GetCorrection(AnimatorServicesContext asc,
            Dictionary<(GameObject target, string property), Correction> corrections,
            SkinnedMeshRenderer renderer, int shapeIndex)
        {
            var shapeName = renderer.sharedMesh.GetBlendShapeName(shapeIndex);
            var property = $"blendShape.{shapeName}";
            var key = (renderer.gameObject, property);
            if (!corrections.TryGetValue(key, out var correction))
            {
                var path = asc.ObjectPathRemapper.GetVirtualPathForObject(renderer.gameObject);
                correction = new Correction(renderer, shapeIndex, $"{renderer.name}.{shapeName}",
                    EditorCurveBinding.FloatCurve(path, typeof(SkinnedMeshRenderer), property));
                corrections.Add(key, correction);
            }

            return correction;
        }

        internal static AnimationCurve NormalizePoseCurve(AnimationCurve curve, float duration)
        {
            if (duration <= 0f)
                return AnimationCurve.Constant(0f, 1f, curve.Evaluate(0f));

            var keys = curve.keys;
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i].time /= duration;
                keys[i].inTangent *= duration;
                keys[i].outTangent *= duration;
            }

            // Pad short tracks so every correction clip uses the full 0–1 Motion Time range.
            var first = keys[0];
            var last = keys[keys.Length - 1];
            if (first.time > 0f)
                keys[0].inTangent = 0f;
            if (last.time < 1f)
                keys[keys.Length - 1].outTangent = 0f;

            var result = new AnimationCurve(keys);
            if (first.time > 0f) result.AddKey(new Keyframe(0f, first.value));
            if (last.time < 1f) result.AddKey(new Keyframe(1f, last.value));
            return result;
        }

        private static ObjectReferenceKeyframe[] NormalizeObjectCurve(ObjectReferenceKeyframe[] curve, float duration)
        {
            var keys = new List<ObjectReferenceKeyframe>(curve.Length + 2);
            if (duration > 0f)
            {
                foreach (var key in curve)
                    keys.Add(new ObjectReferenceKeyframe { time = key.time / duration, value = key.value });
            }
            else
            {
                keys.Add(new ObjectReferenceKeyframe { time = 0f, value = curve[0].value });
            }

            if (keys[0].time > 0f)
                keys.Insert(0, new ObjectReferenceKeyframe { time = 0f, value = keys[0].value });
            if (keys[keys.Count - 1].time < 1f)
                keys.Add(new ObjectReferenceKeyframe { time = 1f, value = keys[keys.Count - 1].value });
            return keys.ToArray();
        }

        private static IEnumerable<EditorCurveBinding> PropertyBindings(VirtualClip clip) =>
            clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings());

        private static void RemoveConflictingOverrides(AnimatorServicesContext asc, GameObject avatarRoot,
            IEnumerable<Correction> corrections)
        {
            var outputs = corrections.SelectMany(correction => PropertyBindings(correction.OverrideClip)
                .Select(binding => (correction, binding))).ToList();
            if (outputs.Count == 0) return;

            (GameObject target, Type type, string property) Key(EditorCurveBinding binding)
            {
                var target = asc.ObjectPathRemapper.GetObjectForPath(binding.path);
                var type = binding.type;
                if (target != null && typeof(Component).IsAssignableFrom(type))
                    type = target.GetComponent(type)?.GetType() ?? type;
                return (target, type, binding.propertyName);
            }

            // NDMF stores virtualized source motions in synthetic controllers as well as actual avatar layers.
            var authored = asc.ControllerContext.Controllers
                .Where(entry => !(entry.Key is IVirtualizeMotion))
                .SelectMany(entry => entry.Value.AllReachableNodes().OfType<VirtualClip>())
                .Where(clip => !clip.IsMarkerClip)
                .Distinct()
                .SelectMany(PropertyBindings)
                .Select(Key)
                .ToHashSet();
            authored.UnionWith(corrections.Select(correction => Key(correction.MeshBinding)));

            foreach (var group in outputs.GroupBy(output => Key(output.binding)))
            {
                var (target, type, property) = group.Key;
                var representative = group.First();
                string reason;
                if (target == null)
                    reason = "the target could not be resolved";
                else if (target == avatarRoot && ((type == typeof(GameObject) && property == "m_IsActive") ||
                    (typeof(Animator).IsAssignableFrom(type) && property == "m_Enabled")))
                    reason = "the binding could disable the avatar Animator";
                else if (authored.Contains(group.Key))
                    reason = "the property is already driven by the avatar";
                else if (group.Any(output => output.correction != representative.correction))
                    reason = "more than one BlendShape drives the property";
                else
                    continue;

                Debug.LogWarning($"[RNE Blendshape Animation Sync] Skipping {representative.binding.path} " +
                    $"({type.Name}.{property}) because {reason}.", representative.correction.Renderer);
                foreach (var (correction, binding) in group)
                {
                    if (binding.isPPtrCurve)
                        correction.OverrideClip.SetObjectCurve(binding, null);
                    else
                        correction.OverrideClip.SetFloatCurve(binding, null);
                }
            }
        }

        private static void BakeInitialOverrides(AnimatorServicesContext asc, IEnumerable<Correction> corrections)
        {
            foreach (var correction in corrections)
            {
                var source = correction.OverrideClip;
                var weight = Mathf.Clamp01(correction.Renderer.GetBlendShapeWeight(correction.ShapeIndex) / 100f);
                foreach (var group in PropertyBindings(source)
                    .GroupBy(binding => asc.ObjectPathRemapper.GetObjectForPath(binding.path)))
                {
                    if (group.Key == null) continue;
                    var clip = new AnimationClip { hideFlags = HideFlags.HideAndDontSave };
                    try
                    {
                        foreach (var binding in group)
                        {
                            var localBinding = binding;
                            localBinding.path = "";
                            if (binding.isPPtrCurve)
                                ApplyInitialObjectReference(group.Key, localBinding, source.GetObjectCurve(binding), weight);
                            else
                                AnimationUtility.SetEditorCurve(clip, localBinding, source.GetFloatCurve(binding));
                        }
                        if (!clip.empty) clip.SampleAnimation(group.Key, weight);
                    }
                    finally
                    {
                        DestroyImmediate(clip);
                    }
                }
            }
        }

        private static void ApplyInitialObjectReference(GameObject target, EditorCurveBinding binding,
            ObjectReferenceKeyframe[] keys, float time)
        {
            var animated = AnimationUtility.GetAnimatedObject(target, binding);
            if (animated == null && typeof(Component).IsAssignableFrom(binding.type))
                animated = target.GetComponent(binding.type);
            if (animated == null) return;

            using var serialized = new SerializedObject(animated);
            var property = serialized.FindProperty(binding.propertyName);
            if (property == null || property.propertyType != SerializedPropertyType.ObjectReference)
            {
                Debug.LogWarning($"[RNE Blendshape Animation Sync] Could not apply the initial reference for " +
                    $"{binding.type.Name}.{binding.propertyName}.", target);
                return;
            }

            // Reference curves are stepped. A null key explicitly clears the reference.
            var value = keys[0].value;
            for (var i = 1; i < keys.Length && keys[i].time <= time; i++) value = keys[i].value;
            property.objectReferenceValue = value;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void AddReferencePoseCurves(
            AnimatorServicesContext asc, VirtualClip referencePose, VirtualClip transformClip,
            HashSet<(string path, string property)> animatedTransforms)
        {
            foreach (var binding in transformClip.GetFloatCurveBindings())
            {
                // Only reset properties without an authored animation below the correction layers.
                if (animatedTransforms.Contains(TransformProperty(binding))) continue;

                var target = asc.ObjectPathRemapper.GetObjectForPath(binding.path);
                if (target == null) continue;

                if (TryGetTransformRest(target.transform, binding, out var rest))
                    referencePose.SetFloatCurve(binding, AnimationCurve.Constant(0f, 1f, rest));
            }
        }

        private static (string path, string property) TransformProperty(EditorCurveBinding binding)
        {
            var property = binding.propertyName;
            var dot = property.LastIndexOf('.');
            if (dot >= 0) property = property.Substring(0, dot);
            // Unity blends the transform channels as a vector or rotation, even for single-axis curves.
            if (property == "localEulerAngles" || property == "localEulerAnglesRaw" || property == "localEulerAnglesBaked")
                property = "m_LocalRotation";
            return (binding.path, property);
        }

        private static bool TryGetTransformRest(Transform target, EditorCurveBinding binding, out float rest)
        {
            var property = binding.propertyName;
            var axis = property.Length > 2 && property[property.Length - 2] == '.'
                ? "xyzw".IndexOf(property[property.Length - 1])
                : -1;
            if (axis >= 0)
            {
                switch (property.Substring(0, property.Length - 2))
                {
                    case "m_LocalPosition" when axis < 3:
                        rest = target.localPosition[axis];
                        return true;
                    case "m_LocalScale" when axis < 3:
                        rest = target.localScale[axis];
                        return true;
                    case "m_LocalRotation":
                        rest = target.localRotation[axis];
                        return true;
                    case "localEulerAngles" when axis < 3:
                    case "localEulerAnglesRaw" when axis < 3:
                    case "localEulerAnglesBaked" when axis < 3:
                        rest = target.localEulerAngles[axis];
                        return true;
                }
            }

            binding.path = "";
            return AnimationUtility.GetFloatValue(target.gameObject, binding, out rest);
        }

        private static VirtualAvatarMask CreateOutputMask(AnimatorServicesContext asc,
            IEnumerable<EditorCurveBinding> bindings)
        {
            var mask = new AvatarMask { name = "BlendShape Sync Targets" };
            for (var part = AvatarMaskBodyPart.Root; part < AvatarMaskBodyPart.LastBodyPart; part++)
                mask.SetHumanoidBodyPartActive(part, false);

            var result = asc.ControllerContext.CloneContext.Clone(mask)!;
            DestroyImmediate(mask);
            result.Elements = bindings.Select(binding => binding.path).Distinct()
                .ToImmutableDictionary(path => path, _ => 1f);
            return result;
        }

        private static void AddOutputLayers(AnimatorServicesContext asc, VirtualAnimatorController fx,
            Correction correction, string parameter, string propertyTime)
        {
            var initialWeight = correction.Renderer.GetBlendShapeWeight(correction.ShapeIndex) / 100f;
            fx.SetParameter(parameter, new AnimatorControllerParameter
            {
                type = AnimatorControllerParameterType.Float,
                defaultFloat = initialWeight
            });
            if (propertyTime != parameter)
            {
                fx.SetParameter(propertyTime, new AnimatorControllerParameter
                {
                    type = AnimatorControllerParameterType.Float,
                    defaultFloat = initialWeight * PropertyTimeScale(correction.OverrideClip)
                });
            }

            var zero = VirtualClip.Create($"{correction.Name} 0");
            zero.SetFloatCurve(correction.MeshBinding, AnimationCurve.Constant(0f, 1f, 0f));
            var full = VirtualClip.Create($"{correction.Name} 100");
            full.SetFloatCurve(correction.MeshBinding, AnimationCurve.Constant(0f, 1f, 100f));

            var meshMotion = VirtualBlendTree.Create(correction.Name);
            meshMotion.BlendType = BlendTreeType.Simple1D;
            meshMotion.BlendParameter = parameter;
            meshMotion.UseAutomaticThresholds = false;
            meshMotion.MinThreshold = 0f;
            meshMotion.MaxThreshold = 1f;
            meshMotion.Children = ImmutableList.Create(
                new VirtualBlendTree.VirtualChildMotion { Motion = zero, Threshold = 0f },
                new VirtualBlendTree.VirtualChildMotion { Motion = full, Threshold = 1f });

            // Mesh weights are absolute; Transform curves contribute offsets from their first pose.
            AddOutputLayer(fx, $"{correction.Name} (BlendShape Weight)", meshMotion, AnimatorLayerBlendingMode.Override,
                CreateOutputMask(asc, new[] { correction.MeshBinding }));
            var transforms = correction.TransformClip.GetFloatCurveBindings().ToArray();
            if (transforms.Length > 0)
            {
                var transformState = AddOutputLayer(fx, $"{correction.Name} (Transform Correction)",
                    correction.TransformClip, AnimatorLayerBlendingMode.Additive, CreateOutputMask(asc, transforms));
                transformState.TimeParameter = parameter;
                // With Write Defaults off, Unity's additive layers can add unkeyed nonzero defaults.
                transformState.WriteDefaultValues = true;
            }

            if (PropertyBindings(correction.OverrideClip).Any())
            {
                // Unity masks MeshFilter mesh-reference curves even when the target path is enabled.
                // With Write Defaults off, this layer only writes the properties keyed in the clip.
                var propertyState = AddOutputLayer(fx, $"{correction.Name} (Property Sync)",
                    correction.OverrideClip, AnimatorLayerBlendingMode.Override, null);
                propertyState.TimeParameter = propertyTime;
            }
        }

        private static VirtualState AddOutputLayer(
            VirtualAnimatorController fx, string name, VirtualMotion motion, AnimatorLayerBlendingMode mode,
            VirtualAvatarMask mask)
        {
            var layer = fx.AddLayer(new LayerPriority(int.MaxValue), name);
            layer.DefaultWeight = 1f;
            layer.BlendingMode = mode;
            layer.AvatarMask = mask;
            var machine = layer.StateMachine!;
            machine.Name = "BlendShape Sync";
            var state = machine.AddState("Apply Correction", motion);
            state.WriteDefaultValues = false;
            machine.DefaultState = state;
            return state;
        }

        private sealed class Correction
        {
            public readonly SkinnedMeshRenderer Renderer;
            public readonly int ShapeIndex;
            public readonly string Name;
            public readonly EditorCurveBinding MeshBinding;
            public readonly VirtualClip TransformClip;
            public readonly VirtualClip OverrideClip;
            public readonly List<(VirtualClip clip, EditorCurveBinding binding, AnimationCurve curve)> Inputs = new();
            public bool HasOtherControllerInput;

            public Correction(SkinnedMeshRenderer renderer, int shapeIndex, string name, EditorCurveBinding meshBinding)
            {
                Renderer = renderer;
                ShapeIndex = shapeIndex;
                Name = name;
                MeshBinding = meshBinding;
                TransformClip = VirtualClip.Create($"{name} Transform Correction");
                OverrideClip = VirtualClip.Create($"{name} Property Sync");
            }
        }
    }
}
