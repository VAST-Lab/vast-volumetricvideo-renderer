// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Runtime
{
    // Simple temporal filtering: average stationary frames,
    // optionally reproject history during camera motion
    class GaussianSplatTemporalAccumulator : IDisposable
    {
        const int k_MaxFrames = 64;

        internal class History : IDisposable
        {
            public RenderTexture previous, next;
            public int sceneHash, viewHash, frames;
            public bool orthographic;
            public bool wasReprojecting;
            public Matrix4x4 viewProjection;
            public Matrix4x4 nonJitteredProjection;
            public Vector3 lastCamPos;
            public Vector3 lastCamForward;
#if GS_ENABLE_URP
            public RTHandle previousHandle, nextHandle;
#endif

            public void Dispose()
            {
#if GS_ENABLE_URP
                previousHandle?.Release();
                nextHandle?.Release();
#endif
                Object.DestroyImmediate(previous);
                Object.DestroyImmediate(next);
            }
        }

        static readonly int s_RenderSize = Shader.PropertyToID("_SplatRenderSize");
        static readonly int s_History = Shader.PropertyToID("_SplatHistory");
        static readonly int s_FrameWeight = Shader.PropertyToID("_SplatFrameWeight");
        static readonly int s_InvViewProjection = Shader.PropertyToID("_SplatInvViewProjection");
        static readonly int s_PreviousViewProjection = Shader.PropertyToID("_SplatPreviousViewProjection");
        static readonly int s_CameraPosition = Shader.PropertyToID("_SplatCameraPosition");
        static readonly int s_Orthographic = Shader.PropertyToID("_SplatOrthographic");
        static readonly int s_MaxRetention = Shader.PropertyToID("_SplatMaxRetention");
        readonly Dictionary<(Camera camera, int eye), History> m_Histories = new();
        readonly List<(Camera camera, int eye)> m_DeadCameras = new();
        readonly MaterialPropertyBlock m_Properties = new();

        public void Dispose()
        {
            foreach (var history in m_Histories.Values)
                history.Dispose();
            m_Histories.Clear();
        }

        public void Reset(Camera camera)
        {
            foreach (var key in m_Histories.Keys)
            {
                if (key.camera == camera)
                    m_DeadCameras.Add(key);
            }
            foreach (var key in m_DeadCameras)
                Reset(key);
            m_DeadCameras.Clear();
        }

        void Reset((Camera camera, int eye) key)
        {
            if (m_Histories.Remove(key, out var history))
                history.Dispose();
        }

        // regular non-XR rendering uses eye 0
        internal History Prepare(Camera camera, int width, int height, int eye = 0)
        {
            // handle potentially gone cameras
            foreach (var key in m_Histories.Keys)
            {
                if (!key.camera)
                    m_DeadCameras.Add(key);
            }
            foreach (var key in m_DeadCameras)
                Reset(key);
            m_DeadCameras.Clear();

            var cameraEye = (camera, eye);
            if (m_Histories.TryGetValue(cameraEye, out var history) &&
                (history.previous.width != width || history.previous.height != height))
            {
                Reset(cameraEye);
                history = null;
            }
            if (history == null)
            {
                history = new History();
                var desc = new RenderTextureDescriptor(width, height, GraphicsFormat.R16G16B16A16_SFloat, 0);
                history.previous = new RenderTexture(desc) {name = "Splat history", hideFlags = HideFlags.HideAndDontSave};
                history.next = new RenderTexture(desc) {name = "Splat accumulation", hideFlags = HideFlags.HideAndDontSave};
                history.previous.Create();
                history.next.Create();
#if GS_ENABLE_URP
                history.previousHandle = RTHandles.Alloc(history.previous);
                history.nextHandle = RTHandles.Alloc(history.next);
#endif
                m_Histories.Add(cameraEye, history);
            }

            return history;
        }

        public RenderTexture Accumulate(CommandBuffer cmb, Camera camera, Material material, int sceneHash,
            StochasticTemporalFilter filter, int width, int height, Matrix4x4 viewProjection, int eye = 0, Matrix4x4? view = null)
        {
            var history = Prepare(camera, width, height, eye);
            Matrix4x4 viewMatrix = view ?? camera.worldToCameraMatrix;
            Matrix4x4 invView = viewMatrix.inverse;
            Vector3 camPos = invView.GetColumn(3);
            Vector3 camFwd = -((Vector3)invView.GetColumn(2)).normalized;

            int hash = HashCode.Combine(sceneHash, filter, camera.pixelRect, camera.cullingMask, camera.targetTexture);
            // note: use non-jittered camera projection; jitter should not
            // reset our history
            Matrix4x4 nonJitteredProj = camera.nonJitteredProjectionMatrix;
            int viewHash = HashCode.Combine(viewMatrix, nonJitteredProj);
            bool valid = (history.frames > 0 || history.wasReprojecting) &&
                         history.sceneHash == hash &&
                         history.orthographic == camera.orthographic;

            // Small motion deadzone prevents SmoothDamp/Slerp micro-drift from repeatedly resetting accumulation
            bool projChanged = history.nonJitteredProjection != nonJitteredProj;
            bool moved = !valid || projChanged ||
                         (history.viewHash != viewHash &&
                          (Vector3.Distance(camPos, history.lastCamPos) > 0.0005f ||
                           Vector3.Angle(camFwd, history.lastCamForward) > 0.02f));

            bool reproject = valid && moved && filter == StochasticTemporalFilter.Reprojected;
            float maxRetention = Mathf.Clamp(GaussianSplatRenderingOptions.instance.m_ReprojectionMaxRetention, 0.5f, 0.96f);

            if (!valid)
            {
                history.frames = 0;
                history.wasReprojecting = false;
            }
            else if (reproject)
            {
                // Maintain smooth reprojection state without resetting stationary history abruptly
                history.frames = 0;
                history.wasReprojecting = true;
            }
            else if (moved)
            {
                // SimpleAccumulation resets on camera motion
                history.frames = 0;
                history.wasReprojecting = false;
            }
            else if (history.wasReprojecting)
            {
                // Smooth handoff from reprojected motion -> stationary convergence:
                // seed frame count to the EMA's effective history weight so the first stationary frame
                // does not spike to 50% raw 1-spp stochastic noise.
                int effectiveSamples = Mathf.Clamp(Mathf.RoundToInt(1f / Mathf.Max(0.08f, 1f - maxRetention)), 4, 12);
                history.frames = effectiveSamples;
                history.wasReprojecting = false;
            }

            if (reproject || history.frames < k_MaxFrames)
            {
                m_Properties.Clear();
                m_Properties.SetTexture(s_History, history.previous);
                m_Properties.SetFloat(s_FrameWeight, reproject ? (1f - maxRetention) : 1.0f / ++history.frames);
                if (reproject)
                {
                    m_Properties.SetVector(s_RenderSize, new Vector4(width, height, 0, 0));
                    m_Properties.SetMatrix(s_InvViewProjection, viewProjection.inverse);
                    m_Properties.SetMatrix(s_PreviousViewProjection, history.viewProjection);
                    m_Properties.SetVector(s_CameraPosition, camPos);
                    m_Properties.SetInteger(s_Orthographic, camera.orthographic ? 1 : 0);
                    m_Properties.SetFloat(s_MaxRetention, maxRetention);
                }
                cmb.SetRenderTarget(history.next);
                cmb.SetViewport(new Rect(0, 0, width, height));
                cmb.SetKeyword(material, new LocalKeyword(material.shader, "SPLAT_REPROJECTED"), reproject);
                cmb.DrawProcedural(Matrix4x4.identity, material, 1, MeshTopology.Triangles, 3, 1, m_Properties);
                (history.previous, history.next) = (history.next, history.previous);
#if GS_ENABLE_URP
                (history.previousHandle, history.nextHandle) = (history.nextHandle, history.previousHandle);
#endif
            }
            history.sceneHash = hash;
            history.viewHash = viewHash;
            history.orthographic = camera.orthographic;
            history.viewProjection = viewProjection;
            history.nonJitteredProjection = nonJitteredProj;
            history.lastCamPos = camPos;
            history.lastCamForward = camFwd;

#if UNITY_EDITOR
            // in scene view, keep on repainting it, until converges to maximum # of frames
            if (!Application.isPlaying && camera.cameraType == CameraType.SceneView && history.frames < k_MaxFrames)
                UnityEditor.SceneView.RepaintAll();
#endif
            return history.previous;
        }
    }
}
