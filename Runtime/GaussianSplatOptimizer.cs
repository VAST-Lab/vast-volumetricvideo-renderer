// SPDX-License-Identifier: MIT
using UnityEngine;

namespace GaussianSplatting.Runtime
{
    /// <summary>
    /// Stores the deterministic import & optimization settings used to generate this GaussianSplatRenderer's asset,
    /// enabling fast in-scene iteration (tweaking splat count, SH degree, cleanup mode, packaging, and colliders).
    /// Has zero runtime overhead.
    /// </summary>
    [DisallowMultipleComponent]
    public class GaussianSplatOptimizer : MonoBehaviour
    {
        public GaussianSplatOptimizationSettings m_Settings = new();

        [Header("Last Generation Info")]
        public string m_LastOutputPath;
        public long m_LastOutputBytes;
        public string m_LastGeneratedUtc;
        public Matrix4x4 m_LastUnityFromSource = Matrix4x4.identity;
        public bool m_HasUnityFromSource;
    }
}
