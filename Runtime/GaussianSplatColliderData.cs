// SPDX-License-Identifier: MIT
using System;
using UnityEngine;

namespace GaussianSplatting.Runtime
{
    /// <summary>
    /// Serializable manifest matching the .colliders.json sidecar produced by
    /// tools~/extract_interior_colliders.py. Compatible with UnityEngine.JsonUtility and WebGPU/IL2CPP.
    /// </summary>
    [Serializable]
    public class GaussianSplatColliderManifest
    {
        public int version = 1;
        public string coordinateSystem = "unity_lh_yup";
        public bool watertight;
        public float floorY;
        public float ceilingY = 3.5f;
        public float[] suggestedSpawnPoint;
        public float suggestedSpawnClearance;
        public float[] boundsMin;
        public float[] boundsMax;
        public GaussianSplatColliderPrimitive[] colliders;

        public bool TryGetSuggestedSpawn(out Vector3 localPos)
        {
            if (suggestedSpawnPoint != null && suggestedSpawnPoint.Length == 3)
            {
                localPos = new Vector3(suggestedSpawnPoint[0], suggestedSpawnPoint[1], suggestedSpawnPoint[2]);
                return true;
            }
            localPos = Vector3.zero;
            return false;
        }
    }

    [Serializable]
    public class GaussianSplatColliderPrimitive
    {
        public string name;
        /// <summary>"box", "capsule", or "sphere"</summary>
        public string type;
        /// <summary>"floor", "ceiling", "wall", or "obstacle"</summary>
        public string category;
        public float[] center;
        public float[] rotationEuler;
        public float[] size;
        public float radius = 0.5f;
        public float height = 2.0f;

        public Vector3 GetCenter() =>
            center != null && center.Length == 3 ? new Vector3(center[0], center[1], center[2]) : Vector3.zero;

        public Quaternion GetRotation() =>
            rotationEuler != null && rotationEuler.Length == 3
                ? Quaternion.Euler(rotationEuler[0], rotationEuler[1], rotationEuler[2])
                : Quaternion.identity;

        public Vector3 GetSize() =>
            size != null && size.Length == 3 ? new Vector3(size[0], size[1], size[2]) : Vector3.one;
    }
}
