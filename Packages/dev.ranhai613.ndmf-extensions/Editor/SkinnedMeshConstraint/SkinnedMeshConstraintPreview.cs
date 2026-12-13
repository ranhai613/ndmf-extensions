using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ranhai613.NDMFExtensions
{
    internal sealed class SkinnedMeshConstraintPreview : IRenderFilter
    {
        private static readonly TogglablePreviewNode EnableNode = TogglablePreviewNode.Create(
            () => "RNE Skinned Mesh Constraint", "ranhai613.NDMFExtensions/SkinnedMeshConstraint");

        public IEnumerable<TogglablePreviewNode> GetPreviewControlNodes()
        {
            yield return EnableNode;
        }

        public bool IsEnabled(ComputeContext context) => context.Observe(EnableNode.IsEnabled);

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
        {
            var groups = ImmutableList.CreateBuilder<RenderGroup>();
            foreach (var avatar in context.GetAvatarRoots())
            {
                if (!GetComponents(context, avatar).Any()) continue;
                var renderers = context.GetComponentsInChildren<Renderer>(avatar, true)
                    .Where(renderer => renderer is MeshRenderer or SkinnedMeshRenderer).ToArray();
                if (renderers.Length > 0)
                    groups.Add(RenderGroup.For(renderers).WithData(avatar, (left, right) => left == right));
            }
            return groups.ToImmutable();
        }

        private static IEnumerable<RNESkinnedMeshConstraint> GetComponents(ComputeContext context, GameObject avatar)
        {
            return context.GetComponentsInChildren<RNESkinnedMeshConstraint>(avatar, true)
                .Where(component => context.Observe(component, c => c.enabled && c.BakedBinding != null && c.BakedBinding.IsBaked) &&
                    context.ActiveInHierarchy(component.gameObject));
        }

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs,
            ComputeContext context)
        {
            var avatar = group.GetData<GameObject>();
            var pairs = proxyPairs.ToDictionary(pair => pair.Item1, pair => pair.Item2);
            var shadows = PreviewContext.Instance.ShadowBoneManager;
            var targets = new Dictionary<Transform, (SkinnedMeshRenderer source, SurfacePoint point,
                SkinnedMeshSurfaceBinding saved, SkinnedMeshConstraintBuilder.BlendshapeMotion motion, Func<Pose?> bonePose)>();
            foreach (var transform in context.GetComponentsInChildren<Transform>(avatar, true))
                context.Observe(transform, t => (t.parent, t.name));

            foreach (var component in GetComponents(context, avatar))
            {
                context.Observe(component);
                var source = AvatarRelativeReference.Resolve(avatar.transform, component.SourceMesh, component.SourceMeshPath);
                if (source == null || !source.transform.IsChildOf(avatar.transform)) continue;
                var mesh = context.Observe(source, s => s.sharedMesh);
                if (mesh == null || !SkinnedMeshSurfaceBinding.TryResolve(context.Observe(mesh), component.BakedBinding, out var point))
                    continue;
                if (component.FollowsBonesOnly) context.Observe(source, r => r.bones, Enumerable.SequenceEqual);
                if (DependsOnDestination(source, point, component.transform)) continue;
                SkinnedMeshConstraintBuilder.BlendshapeMotion motion = null;
                Func<Pose?> bonePose = null;
                if (component.FollowsBlendshapeOnly)
                {
                    var parent = component.transform.parent;
                    if (parent != null) context.Observe(parent, t => t.localToWorldMatrix);
                    foreach (var bone in context.Observe(source, r => r.bones, Enumerable.SequenceEqual))
                        if (bone != null) context.Observe(bone, t => t.localToWorldMatrix);
                    motion = SkinnedMeshConstraintBuilder.CreatePreviewBlendshapeMotion(component, source, avatar.transform);
                    if (motion == null) continue;
                }
                else if (component.FollowsBonesOnly)
                {
                    bonePose = SkinnedMeshConstraintBuilder.CreateBonePreviewSampler(source, point, avatar.transform,
                        component.BakedBinding, shadows.GetBone);
                    if (bonePose == null) continue;
                }
                targets.Add(component.transform, (source, point, component.BakedBinding, motion, bonePose));
            }

            var destinations = targets.Keys.ToDictionary(target => target, shadows.GetBone);
            foreach (var renderer in pairs.Keys)
            {
                Register(renderer, renderer.transform);
                Register(renderer, context.Observe(renderer, r => r.probeAnchor));
                if (!(renderer is SkinnedMeshRenderer skinned)) continue;
                Register(renderer, context.Observe(skinned, r => r.rootBone));
                foreach (var bone in context.Observe(skinned, r => r.bones, Enumerable.SequenceEqual)) Register(renderer, bone);
            }

            var node = new Node(avatar.transform);
            var direct = new List<(Transform target, Transform shadow, SkinnedMeshRenderer source,
                SkinnedMeshConstraintBuilder.BlendshapeMotion motion)>();
            foreach (var (target, value) in targets)
            {
                if (value.motion != null)
                {
                    direct.Add((target, destinations[target], value.source, value.motion));
                    continue;
                }
                if (value.bonePose != null)
                {
                    node.AddBonePose(destinations[target], value.bonePose);
                    continue;
                }
                pairs.TryGetValue(value.source, out var proxy);
                node.Add(destinations[target], value.source, proxy as SkinnedMeshRenderer, value.point, value.saved);
            }
            node.AddBlendshapeMotions(direct);
            return Task.FromResult<IRenderFilterNode>(node);

            void Register(Renderer renderer, Transform reference)
            {
                for (var ancestor = reference; ancestor != null; ancestor = ancestor.parent)
                {
                    if (!destinations.ContainsKey(ancestor)) continue;
                    shadows.ReplaceBone(renderer, reference, shadows.GetBone(reference));
                    return;
                }
            }
        }

        private static bool DependsOnDestination(SkinnedMeshRenderer renderer, SurfacePoint point, Transform destination)
        {
            if (renderer.transform.IsChildOf(destination)) return true;
            var mesh = renderer.sharedMesh;
            var counts = mesh.GetBonesPerVertex();
            var weights = mesh.GetAllBoneWeights();
            var bones = renderer.bones;
            var offset = 0;
            for (var i = 0; i < counts.Length; i++)
            {
                var end = offset + counts[i];
                if (i == point.A || i == point.B || i == point.C)
                {
                    for (var j = offset; j < end; j++)
                    {
                        var index = weights[j].boneIndex;
                        if (index < bones.Length && bones[index] != null && bones[index].IsChildOf(destination))
                            return true;
                    }
                }
                offset = end;
            }
            return false;
        }

        private sealed class Node : IRenderFilterNode
        {
            private readonly Transform _root;
            private readonly Dictionary<SkinnedMeshRenderer, (Mesh sourceMesh, Mesh baked, List<Vector3> vertices, float[] weights)> _samples = new();
            private readonly List<(Transform shadow, SkinnedMeshRenderer source, SkinnedMeshRenderer proxy,
                SurfacePoint point, SkinnedMeshSurfaceBinding saved)> _bindings = new();
            private readonly List<(Transform shadow, Pose pose)> _poses = new();
            private readonly List<(Transform shadow, Func<Pose?> sample)> _bonePoses = new();
            private readonly List<(Transform shadow, Pose rest)> _directRests = new();
            private readonly List<(Transform shadow, Transform sampled)> _directTargets = new();
            private (SkinnedMeshRenderer renderer, Mesh mesh, int shape)[] _drivers;
            private float[] _weights;
            private BlendShapePoseSampler _sampler;

            public RenderAspects WhatChanged => RenderAspects.Shapes;

            internal Node(Transform root) => _root = root;

            internal void AddBonePose(Transform shadow, Func<Pose?> sample) => _bonePoses.Add((shadow, sample));

            internal void AddBlendshapeMotions(IEnumerable<(Transform target, Transform shadow,
                SkinnedMeshRenderer source, SkinnedMeshConstraintBuilder.BlendshapeMotion motion)> motions)
            {
                var rests = new Dictionary<Transform, Pose>();
                var shadows = new Dictionary<Transform, Transform>();
                var layers = new Dictionary<(SkinnedMeshRenderer renderer, Mesh mesh, int shape),
                    List<(Transform target, EditorCurveBinding binding, AnimationCurve curve)>>();
                foreach (var (target, shadow, source, motion) in motions)
                {
                    _directRests.Add((shadow, motion.Rest));
                    rests.Add(target, motion.Rest);
                    shadows.Add(target, shadow);
                    foreach (var (shape, curves) in motion.Curves)
                    {
                        var key = (source, source.sharedMesh, shape);
                        if (!layers.TryGetValue(key, out var layer))
                            layers.Add(key, layer = new());
                        foreach (var (property, curve) in curves)
                            layer.Add((target, EditorCurveBinding.FloatCurve("", typeof(Transform), property), curve));
                    }
                }

                if (layers.Count == 0) return;
                _drivers = layers.Keys.ToArray();
                _weights = new float[_drivers.Length];
                _sampler = new BlendShapePoseSampler(layers.Values.ToArray(),
                    NDMFPreviewSceneManager.GetPreviewScene(), rests);
                foreach (var (target, sampled) in _sampler.Targets)
                    _directTargets.Add((shadows[target], sampled));
            }

            internal void Add(Transform shadow, SkinnedMeshRenderer source, SkinnedMeshRenderer proxy, SurfacePoint point,
                SkinnedMeshSurfaceBinding saved)
            {
                _bindings.Add((shadow, source, proxy, point, saved));
                if (!_samples.ContainsKey(source))
                    _samples.Add(source, (source.sharedMesh, new Mesh { hideFlags = HideFlags.HideAndDontSave }, new List<Vector3>(),
                        new float[source.sharedMesh.blendShapeCount]));
            }

            public void OnFrameGroup()
            {
                if (_root == null) return;
                foreach (var (shadow, rest) in _directRests)
                    if (shadow != null) shadow.SetLocalPositionAndRotation(rest.position, rest.rotation);
                if (_sampler != null)
                {
                    for (var i = 0; i < _drivers.Length; i++)
                    {
                        var (renderer, mesh, shape) = _drivers[i];
                        _weights[i] = renderer != null && renderer.sharedMesh == mesh
                            ? Mathf.Clamp01(renderer.GetBlendShapeWeight(shape) / 100f) : 0f;
                    }
                    if (_sampler.Sample(_weights))
                        foreach (var (shadow, sampled) in _directTargets)
                            if (shadow != null) shadow.SetLocalPositionAndRotation(sampled.localPosition, sampled.localRotation);
                }
                _poses.Clear();
                foreach (var (shadow, sample) in _bonePoses)
                    if (shadow != null && sample() is Pose pose)
                        _poses.Add((shadow, pose));
                foreach (var (_, sample) in _samples) sample.vertices.Clear();
                foreach (var (shadow, source, proxy, point, saved) in _bindings)
                {
                    if (shadow == null || source == null || source.sharedMesh == null) continue;
                    var (sourceMesh, baked, vertices, weights) = _samples[source];
                    if (source.sharedMesh != sourceMesh) continue;
                    var renderer = proxy != null && proxy.sharedMesh == sourceMesh ? proxy : source;
                    if (vertices.Count == 0)
                    {
                        if (source.sharedMesh.blendShapeCount != weights.Length) continue;
                        // Scene sliders can change before the renderer proxy's serialized weights refresh.
                        if (renderer != source)
                        {
                            for (var i = 0; i < weights.Length; i++)
                            {
                                weights[i] = renderer.GetBlendShapeWeight(i);
                                renderer.SetBlendShapeWeight(i, source.GetBlendShapeWeight(i));
                            }
                        }
                        try
                        {
                            renderer.BakeMesh(baked, false);
                            baked.GetVertices(vertices);
                        }
                        finally
                        {
                            if (renderer != source)
                                for (var i = 0; i < weights.Length; i++) renderer.SetBlendShapeWeight(i, weights[i]);
                        }
                    }
                    if (Mathf.Max(point.A, Mathf.Max(point.B, point.C)) >= vertices.Count) continue;
                    var matrix = renderer.transform.localToWorldMatrix;
                    if (point.TryPose(matrix.MultiplyPoint3x4(vertices[point.A]), matrix.MultiplyPoint3x4(vertices[point.B]),
                        matrix.MultiplyPoint3x4(vertices[point.C]), _root, saved, out var pose))
                        _poses.Add((shadow, pose));
                }

                // Parent shadows must be updated before their children receive a world pose.
                foreach (var (shadow, pose) in _poses.OrderBy(entry => Depth(entry.shadow)))
                    shadow.SetPositionAndRotation(pose.position, pose.rotation);
            }

            private static int Depth(Transform target)
            {
                var depth = 0;
                for (; target != null; target = target.parent) depth++;
                return depth;
            }

            public void Dispose()
            {
                _sampler?.Dispose();
                foreach (var (_, sample) in _samples)
                    if (sample.baked != null) Object.DestroyImmediate(sample.baked);
            }
        }
    }
}
