using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using UnityEditor;
using UnityEngine;

namespace ranhai613.NDMFExtensions
{
    internal sealed class BlendShapeAnimationSyncPreview : IRenderFilter
    {
        private static readonly TogglablePreviewNode EnableNode = TogglablePreviewNode.Create(
            () => "RNE Blendshape Animation Sync", "ranhai613.NDMFExtensions/BlendShapeAnimationSync");
        private static readonly ConditionalWeakTable<AnimationClip, PublishedValue<int>> ClipRevisions = new();

        static BlendShapeAnimationSyncPreview()
        {
            AnimationUtility.onCurveWasModified += (clip, _, _) =>
            {
                if (clip != null && ClipRevisions.TryGetValue(clip, out var revision)) revision.Value++;
            };
        }

        public IEnumerable<TogglablePreviewNode> GetPreviewControlNodes()
        {
            yield return EnableNode;
        }

        public bool IsEnabled(ComputeContext context)
        {
            return context.Observe(EnableNode.IsEnabled);
        }

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
        {
            var groups = ImmutableList.CreateBuilder<RenderGroup>();
            foreach (var avatar in context.GetAvatarRoots())
            {
                if (avatar == null || !context.ActiveInHierarchy(avatar)) continue;
                if (!GetBindings(context, avatar).Any(binding => binding.SyncClip != null)) continue;

                var renderers = context.GetComponentsInChildren<Renderer>(avatar, true)
                    .Where(renderer => renderer is MeshRenderer or SkinnedMeshRenderer)
                    .ToArray();
                if (renderers.Length > 0)
                    groups.Add(RenderGroup.For(renderers).WithData(avatar, (left, right) => left == right));
            }
            return groups.ToImmutable();
        }

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs,
            ComputeContext context)
        {
            var avatar = group.GetData<GameObject>();
            var corrections = CollectCorrections(context, avatar);
            return Task.FromResult<IRenderFilterNode>(new Node(context, corrections, proxyPairs));
        }

        private static IEnumerable<BlendShapeAnimationBinding> GetBindings(ComputeContext context, GameObject avatar)
        {
            foreach (var component in context.GetComponentsInChildren<RNEBlendshapeAnimationSync>(avatar, true))
            {
                if (!context.Observe(component, c => c.enabled) || !context.ActiveInHierarchy(component.gameObject))
                    continue;
                foreach (var binding in context.Observe(component, c => c.Bindings.ToArray(), Enumerable.SequenceEqual))
                    yield return binding;
            }
        }

        private static Dictionary<(SkinnedMeshRenderer renderer, string shape),
            Dictionary<(Transform target, EditorCurveBinding binding), AnimationCurve>> CollectCorrections(
            ComputeContext context, GameObject avatar)
        {
            var corrections = new Dictionary<(SkinnedMeshRenderer renderer, string shape),
                Dictionary<(Transform target, EditorCurveBinding binding), AnimationCurve>>();
            var root = avatar.transform;
            // Track renames and moves, including paths that initially have no target.
            foreach (var transform in context.GetComponentsInChildren<Transform>(avatar, true))
                context.Observe(transform, t => (t.parent, t.name));

            foreach (var configured in GetBindings(context, avatar))
            {
                var clip = configured.SyncClip;
                if (clip == null || string.IsNullOrEmpty(configured.Blendshape)) continue;
                var renderer = AvatarRelativeReference.Resolve(root, configured.ReferenceMesh, configured.ReferenceMeshPath);
                if (renderer == null || !renderer.transform.IsChildOf(root)) continue;

                var mesh = context.Observe(renderer, r => r.sharedMesh);
                if (mesh == null || context.Observe(mesh).GetBlendShapeIndex(configured.Blendshape) < 0) continue;

                context.Observe(clip);
                context.Observe(ClipRevisions.GetValue(clip, _ => new PublishedValue<int>(0)));
                var key = (renderer, configured.Blendshape);
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    if (binding.type != typeof(Transform) || GetChannel(binding.propertyName) == 0) continue;
                    var target = string.IsNullOrEmpty(binding.path) ? root : root.Find(binding.path);
                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    if (target == null || curve == null || curve.length == 0) continue;

                    if (!corrections.TryGetValue(key, out var curves))
                    {
                        curves = new Dictionary<(Transform, EditorCurveBinding), AnimationCurve>();
                        corrections.Add(key, curves);
                    }
                    curves[(target, binding)] =
                        BlendshapeAnimationSyncProcessor.NormalizePoseCurve(curve, clip.length);
                }
            }
            return corrections;
        }

        [Flags]
        private enum Channels
        {
            Position = 1,
            Rotation = 2,
            Scale = 4
        }

        private static Channels GetChannel(string property)
        {
            if (property.StartsWith("m_LocalPosition.", StringComparison.Ordinal)) return Channels.Position;
            if (property.StartsWith("m_LocalRotation.", StringComparison.Ordinal) ||
                property.StartsWith("localEulerAngles", StringComparison.Ordinal)) return Channels.Rotation;
            if (property.StartsWith("m_LocalScale.", StringComparison.Ordinal)) return Channels.Scale;
            return 0;
        }

        private sealed class Node : IRenderFilterNode
        {
            private readonly (SkinnedMeshRenderer renderer, string shape)[] _sources;
            private readonly float[] _weights;
            private readonly float[] _originalWeights;
            private readonly List<(Transform shadow, Transform sampled, Channels channels)> _targets = new();
            private readonly BlendShapePoseSampler _sampler;

            public RenderAspects WhatChanged => RenderAspects.Shapes;

            internal Node(ComputeContext context, Dictionary<(SkinnedMeshRenderer renderer, string shape),
                Dictionary<(Transform target, EditorCurveBinding binding), AnimationCurve>> corrections,
                IEnumerable<(Renderer, Renderer)> proxyPairs)
            {
                _sources = corrections.Keys.ToArray();
                _weights = new float[_sources.Length];
                _originalWeights = _sources.Select(source => ReadWeight(source.renderer, source.shape)).ToArray();
                if (corrections.Count == 0) return;

                var channels = new Dictionary<Transform, Channels>();
                var layers = corrections.Values.Select(curves => curves.Select(entry =>
                    (entry.Key.target, entry.Key.binding, curve: entry.Value)).ToArray()).ToArray();
                foreach (var layer in layers)
                foreach (var (target, binding, _) in layer)
                {
                    channels.TryGetValue(target, out var mask);
                    channels[target] = mask | GetChannel(binding.propertyName);
                }

                var bones = PreviewContext.Instance.ShadowBoneManager;
                var shadows = channels.Keys.ToDictionary(target => target, bones.GetBone);
                foreach (var (original, _) in proxyPairs)
                {
                    if (original == null) continue;
                    RegisterAffectedBone(original, original.transform);
                    RegisterAffectedBone(original, context.Observe(original, renderer => renderer.probeAnchor));
                    if (original is SkinnedMeshRenderer skinned)
                    {
                        RegisterAffectedBone(original, context.Observe(skinned, renderer => renderer.rootBone));
                        foreach (var bone in context.Observe(skinned, renderer => renderer.bones, Enumerable.SequenceEqual))
                            RegisterAffectedBone(original, bone);
                    }
                }

                _sampler = new BlendShapePoseSampler(layers, NDMFPreviewSceneManager.GetPreviewScene());
                foreach (var (target, sampled) in _sampler.Targets)
                    _targets.Add((shadows[target], sampled, channels[target]));
                EditorApplication.update += RequestRepaintOnWeightChange;

                void RegisterAffectedBone(Renderer renderer, Transform reference)
                {
                    if (reference == null) return;
                    for (var ancestor = reference; ancestor != null; ancestor = ancestor.parent)
                    {
                        if (!channels.ContainsKey(ancestor)) continue;
                        bones.ReplaceBone(renderer, reference, bones.GetBone(reference));
                        return;
                    }
                }
            }

            public void OnFrameGroup()
            {
                if (_sampler == null) return;
                // Renderer proxies can lag changes to the live BlendShape sliders.
                for (var i = 0; i < _sources.Length; i++)
                {
                    var (renderer, shape) = _sources[i];
                    _weights[i] = ReadWeight(renderer, shape);
                }

                if (!_sampler.Sample(_weights)) return;
                foreach (var (shadow, sampled, channels) in _targets)
                {
                    if (shadow == null || sampled == null) continue;
                    if ((channels & Channels.Position) != 0) shadow.localPosition = sampled.localPosition;
                    if ((channels & Channels.Rotation) != 0) shadow.localRotation = sampled.localRotation;
                    if ((channels & Channels.Scale) != 0) shadow.localScale = sampled.localScale;
                }
            }

            private void RequestRepaintOnWeightChange()
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode) return;
                var changed = false;
                for (var i = 0; i < _sources.Length; i++)
                {
                    var (renderer, shape) = _sources[i];
                    var weight = ReadWeight(renderer, shape);
                    if (_originalWeights[i] == weight) continue;
                    _originalWeights[i] = weight;
                    changed = true;
                }
                if (changed) SceneView.RepaintAll();
            }

            private static float ReadWeight(SkinnedMeshRenderer renderer, string shape)
            {
                var mesh = renderer != null ? renderer.sharedMesh : null;
                var index = mesh != null ? mesh.GetBlendShapeIndex(shape) : -1;
                var weight = index >= 0 ? renderer.GetBlendShapeWeight(index) : 0f;
                return float.IsNaN(weight) ? 0f : Mathf.Clamp01(weight / 100f);
            }

            public void Dispose()
            {
                EditorApplication.update -= RequestRepaintOnWeightChange;
                _sampler?.Dispose();
            }
        }
    }
}
