using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace ranhai613.NDMFExtensions
{
    internal sealed class BlendShapePoseSampler : IDisposable
    {
        private readonly Dictionary<Transform, Transform> _targets = new();
        private readonly Dictionary<Transform, (Vector3 position, Quaternion rotation, Vector3 scale)> _restPoses = new();
        private readonly IReadOnlyDictionary<Transform, Pose> _restOverrides;
        private readonly List<AnimationClip> _clips = new();
        private readonly List<AnimationClipPlayable> _layers = new();
        private readonly GameObject _root;
        private PlayableGraph _graph;
        private AnimationLayerMixerPlayable _mixer;
        private AnimationClip _restClip;
        private AnimationClipPlayable _restPlayable;
        private float[] _previousWeights;

        internal IReadOnlyDictionary<Transform, Transform> Targets => _targets;

        internal BlendShapePoseSampler(
            IReadOnlyList<IEnumerable<(Transform target, EditorCurveBinding binding, AnimationCurve curve)>> layers,
            Scene scene = default, IReadOnlyDictionary<Transform, Pose> restOverrides = null)
        {
            _restOverrides = restOverrides;
            _root = new GameObject("BlendShape Sync Pose Sampling") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                if (scene.IsValid()) SceneManager.MoveGameObjectToScene(_root, scene);
                _graph = PlayableGraph.Create("BlendShape Sync Pose Sampling");
                _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var animator = _root.AddComponent<Animator>();
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                var output = AnimationPlayableOutput.Create(_graph, "Pose", animator);
                _mixer = AnimationLayerMixerPlayable.Create(_graph, layers.Count + 1);
                output.SetSourcePlayable(_mixer);

                foreach (var layer in layers)
                {
                    var clip = new AnimationClip { hideFlags = HideFlags.HideAndDontSave };
                    _clips.Add(clip);
                    foreach (var (target, binding, curve) in layer)
                    {
                        if (!_targets.TryGetValue(target, out var proxy))
                        {
                            proxy = new GameObject($"Target{_targets.Count}").transform;
                            proxy.SetParent(_root.transform, false);
                            _targets.Add(target, proxy);
                        }

                        var proxyBinding = binding;
                        proxyBinding.path = proxy.name;
                        AnimationUtility.SetEditorCurve(clip, proxyBinding, curve);
                    }
                }

                for (var i = 0; i < _clips.Count; i++)
                {
                    var playable = AnimationClipPlayable.Create(_graph, _clips[i]);
                    playable.SetSpeed(0);
                    var port = i + 1;
                    _graph.Connect(playable, 0, _mixer, port);
                    _mixer.SetLayerAdditive((uint)port, true);
                    _layers.Add(playable);
                }

                _previousWeights = new float[layers.Count];
                _graph.Play();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool Sample(IReadOnlyList<float> weights)
        {
            if (_root == null) return false;

            var restChanged = _restClip == null;
            foreach (var target in _targets.Keys)
            {
                if (target == null) continue;
                var pose = (target.localPosition, target.localRotation, target.localScale);
                if (_restOverrides != null && _restOverrides.TryGetValue(target, out var rest))
                    pose = (rest.position, rest.rotation, target.localScale);
                if (_restPoses.TryGetValue(target, out var oldPose) && oldPose.Equals(pose)) continue;
                _restPoses[target] = pose;
                restChanged = true;
            }

            if (restChanged)
            {
                // Rebind the base layer when the authored pose changes while keeping the correction layers.
                if (_restPlayable.IsValid()) _restPlayable.Destroy();
                if (_restClip != null) Object.DestroyImmediate(_restClip);
                _restClip = new AnimationClip { hideFlags = HideFlags.HideAndDontSave };
                foreach (var (target, proxy) in _targets)
                {
                    if (target == null) continue;
                    var (position, rotation, scale) = _restPoses[target];
                    AddRestPose(_restClip, proxy.name, position, rotation, scale);
                }
                _restPlayable = AnimationClipPlayable.Create(_graph, _restClip);
                _restPlayable.SetSpeed(0);
                _graph.Connect(_restPlayable, 0, _mixer, 0);
                _mixer.SetInputWeight(0, 1f);
            }

            var evaluate = restChanged;
            for (var i = 0; i < _layers.Count; i++)
            {
                var weight = weights[i];
                if (!restChanged && _previousWeights[i] == weight) continue;
                _previousWeights[i] = weight;
                _layers[i].SetTime(weight);
                _mixer.SetInputWeight(i + 1, weight > 0f ? 1f : 0f);
                evaluate = true;
            }

            if (evaluate) _graph.Evaluate(0f);
            return true;
        }

        private static void AddRestPose(AnimationClip clip, string path, Vector3 position, Quaternion rotation,
            Vector3 scale)
        {
            const string axes = "xyzw";
            for (var axis = 0; axis < 3; axis++)
            {
                clip.SetCurve(path, typeof(Transform), $"m_LocalPosition.{axes[axis]}",
                    AnimationCurve.Constant(0f, 1f, position[axis]));
                clip.SetCurve(path, typeof(Transform), $"m_LocalScale.{axes[axis]}",
                    AnimationCurve.Constant(0f, 1f, scale[axis]));
            }

            for (var axis = 0; axis < 4; axis++)
            {
                clip.SetCurve(path, typeof(Transform), $"m_LocalRotation.{axes[axis]}",
                    AnimationCurve.Constant(0f, 1f, rotation[axis]));
            }
        }

        public void Dispose()
        {
            if (_graph.IsValid()) _graph.Destroy();
            if (_root != null) Object.DestroyImmediate(_root);
            if (_restClip != null) Object.DestroyImmediate(_restClip);
            foreach (var clip in _clips) Object.DestroyImmediate(clip);
            _clips.Clear();
        }
    }
}
