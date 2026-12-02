// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace GaussianSplatting.Runtime
{
    /// <summary>
    /// Builds, bakes, and manages primitive Unity colliders (BoxCollider, CapsuleCollider, SphereCollider)
    /// for a GaussianSplatRenderer. Supports separate Ground, Wall, and Obstacle layers and optional JSON import/export.
    /// Once baked in the Editor, child colliders live directly inside the scene/prefab with zero runtime JSON required.
    /// </summary>
    [ExecuteInEditMode]
    public class GaussianSplatColliderBuilder : MonoBehaviour
    {
        public const string kContainerName = "GeneratedColliders";

        [Header("Optional JSON Sidecar (Not Required Once Baked)")]
        [Tooltip("Optional TextAsset (.colliders.json) if you want runtime loading instead of baked scene colliders.")]
        public TextAsset m_ColliderJsonAsset;

        [Tooltip("Optional path to .colliders.json (relative to StreamingAssets, project root, or URL).")]
        public string m_ColliderJsonPath;

        [Tooltip("Only builds from JSON on Start() if no baked colliders exist under GeneratedColliders.")]
        public bool m_BuildOnStartIfMissing = false;

        [Header("Collider Layers")]
        [Tooltip("Layer assigned to the Floor collider (used for player ground checks).")]
        public int m_GroundLayer = 0;

        [Tooltip("Layer assigned to Wall and Ceiling colliders (blocks both player movement and camera).")]
        public int m_WallLayer = 0;

        [Tooltip("Layer assigned to Obstacle colliders (blocks player movement while allowing free camera passthrough).")]
        public int m_ObstacleLayer = 0;

        [Header("Build Settings")]
        [Tooltip("Include the generated ceiling BoxCollider.")]
        public bool m_IncludeCeiling = true;

#if UNITY_6000_0_OR_NEWER
        [Tooltip("Optional PhysicsMaterial applied to all generated colliders.")]
        public PhysicsMaterial m_PhysicsMaterial;
#else
        [Tooltip("Optional PhysicMaterial applied to all generated colliders.")]
        public PhysicMaterial m_PhysicsMaterial;
#endif

        [Header("Debug Visualization")]
        public bool m_DrawGizmos = true;
        public bool m_DrawGizmosOnlyWhenSelected = false;
        [Range(0f, 0.5f)]
        public float m_GizmoFillAlpha = 0.14f;

        [NonSerialized] private GaussianSplatColliderManifest m_LoadedManifest;

        public GaussianSplatColliderManifest loadedManifest => m_LoadedManifest;
        public string lastError { get; private set; }
        public int builtColliderCount
        {
            get
            {
                var container = transform.Find(kContainerName);
                return container != null ? container.childCount : 0;
            }
        }

        private void Reset()
        {
            AutoDetectProjectLayers();
        }

        /// <summary>
        /// Auto-assigns Ground (or Default), Wall, and Obstacle layers from TagManager if defined in this project.
        /// </summary>
        public void AutoDetectProjectLayers()
        {
            int ground = LayerMask.NameToLayer("Ground");
            m_GroundLayer = ground >= 0 ? ground : 0; // Default

            int wall = LayerMask.NameToLayer("Wall");
            m_WallLayer = wall >= 0 ? wall : 0;

            int obstacle = LayerMask.NameToLayer("Obstacle");
            m_ObstacleLayer = obstacle >= 0 ? obstacle : m_WallLayer;
        }

        private void Start()
        {
            if (!Application.isPlaying)
                return;

            if (m_BuildOnStartIfMissing && builtColliderCount == 0 && HasJsonSource())
            {
                StartCoroutine(LoadAndBuildAsync());
            }
        }

        public bool HasJsonSource() => m_ColliderJsonAsset != null || !string.IsNullOrWhiteSpace(m_ColliderJsonPath);

        public int GetLayerForCategory(string category)
        {
            if (string.Equals(category, "floor", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(category, "ground", StringComparison.OrdinalIgnoreCase))
                return Mathf.Clamp(m_GroundLayer, 0, 31);

            if (string.Equals(category, "obstacle", StringComparison.OrdinalIgnoreCase))
                return Mathf.Clamp(m_ObstacleLayer, 0, 31);

            // walls & ceiling default to Wall layer
            return Mathf.Clamp(m_WallLayer, 0, 31);
        }

        /// <summary>
        /// Re-applies the configured Ground / Wall / Obstacle layers and PhysicsMaterial to existing child colliders
        /// without rebuilding or losing manual Editor adjustments.
        /// </summary>
        public void ApplyLayersToExistingColliders()
        {
            var container = transform.Find(kContainerName);
            if (container == null) return;

            for (int i = 0; i < container.childCount; ++i)
            {
                var child = container.GetChild(i);
                string n = child.name;
                string cat = "wall";
                if (n.StartsWith("Floor", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Ground", StringComparison.OrdinalIgnoreCase))
                    cat = "floor";
                else if (n.StartsWith("Obstacle", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Pillar", StringComparison.OrdinalIgnoreCase))
                    cat = "obstacle";
                else if (n.StartsWith("Ceiling", StringComparison.OrdinalIgnoreCase))
                    cat = "ceiling";

                child.gameObject.layer = GetLayerForCategory(cat);
                if (m_PhysicsMaterial != null && child.TryGetComponent<Collider>(out var col))
                    col.sharedMaterial = m_PhysicsMaterial;
            }
        }

        public string InferSidecarPath()
        {
            var gs = GetComponent<GaussianSplatRenderer>();
            if (gs == null || string.IsNullOrWhiteSpace(gs.m_SourcePath))
                return null;

            string src = GaussianSplatPaths.ToForwardSlashes(gs.m_SourcePath.Trim());
            string dir = Path.GetDirectoryName(src);
            string stem = Path.GetFileNameWithoutExtension(src);
            if (string.IsNullOrEmpty(stem))
                return null;

            string baseStem = stem;
            if (baseStem.EndsWith("_webgpu", StringComparison.OrdinalIgnoreCase))
                baseStem = baseStem.Substring(0, baseStem.Length - "_webgpu".Length);
            else if (baseStem.EndsWith("_desktop", StringComparison.OrdinalIgnoreCase))
                baseStem = baseStem.Substring(0, baseStem.Length - "_desktop".Length);

            string[] candidates =
            {
                string.IsNullOrEmpty(dir) ? $"{baseStem}.colliders.json" : $"{GaussianSplatPaths.ToForwardSlashes(dir)}/{baseStem}.colliders.json",
                string.IsNullOrEmpty(dir) ? $"{stem}.colliders.json" : $"{GaussianSplatPaths.ToForwardSlashes(dir)}/{stem}.colliders.json",
            };

            foreach (string c in candidates)
            {
                if (TryResolveLocalPath(c, out string resolved) && File.Exists(resolved))
                    return c;
            }
            return candidates[0];
        }

        public bool TryResolveLocalPath(string rawPath, out string resolvedPath)
        {
            resolvedPath = null;
            if (string.IsNullOrWhiteSpace(rawPath))
                return false;

            string p = GaussianSplatPaths.ToForwardSlashes(rawPath.Trim());
            if (GaussianSplatPaths.IsUrl(p))
            {
                resolvedPath = p;
                return true;
            }
            if (Path.IsPathRooted(p))
            {
                resolvedPath = Path.GetFullPath(p);
                return true;
            }

            string streaming = GaussianSplatPaths.Combine(Application.streamingAssetsPath, p);
            if (GaussianSplatPaths.IsUrl(streaming) || File.Exists(streaming))
            {
                resolvedPath = streaming;
                return true;
            }

            resolvedPath = Path.GetFullPath(p);
            return true;
        }

        public bool RebuildColliders()
        {
            lastError = null;
            string json = null;

            if (m_ColliderJsonAsset != null)
            {
                json = m_ColliderJsonAsset.text;
            }
            else
            {
                string targetPath = string.IsNullOrWhiteSpace(m_ColliderJsonPath) ? InferSidecarPath() : m_ColliderJsonPath;
                if (!TryResolveLocalPath(targetPath, out string resolved))
                {
                    lastError = "No collider JSON asset or path specified.";
                    return false;
                }
                if (GaussianSplatPaths.IsUrl(resolved))
                {
                    lastError = "Cannot synchronously load collider JSON from URL. Use LoadAndBuildAsync() at runtime.";
                    return false;
                }
                if (!File.Exists(resolved))
                {
                    lastError = $"Collider JSON file not found: {resolved}";
                    return false;
                }
                json = File.ReadAllText(resolved);
            }

            return BuildFromJson(json);
        }

        public IEnumerator LoadAndBuildAsync()
        {
            lastError = null;
            if (m_ColliderJsonAsset != null)
            {
                BuildFromJson(m_ColliderJsonAsset.text);
                yield break;
            }

            string targetPath = string.IsNullOrWhiteSpace(m_ColliderJsonPath) ? InferSidecarPath() : m_ColliderJsonPath;
            if (!TryResolveLocalPath(targetPath, out string resolved))
            {
                lastError = "No collider JSON asset or path specified.";
                yield break;
            }

            if (GaussianSplatPaths.IsUrl(resolved))
            {
                using var req = UnityWebRequest.Get(resolved);
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    lastError = $"Failed to download collider JSON '{resolved}': {req.error}";
                    Debug.LogWarning($"[GaussianSplatColliderBuilder] {lastError}", this);
                    yield break;
                }
                BuildFromJson(req.downloadHandler.text);
            }
            else if (File.Exists(resolved))
            {
                BuildFromJson(File.ReadAllText(resolved));
            }
            else
            {
                lastError = $"Collider JSON file not found: {resolved}";
                Debug.LogWarning($"[GaussianSplatColliderBuilder] {lastError}", this);
            }
        }

        public bool BuildFromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                lastError = "Collider JSON is empty.";
                return false;
            }

            GaussianSplatColliderManifest manifest;
            try
            {
                manifest = JsonUtility.FromJson<GaussianSplatColliderManifest>(json);
            }
            catch (Exception e)
            {
                lastError = $"Failed to parse collider JSON: {e.Message}";
                Debug.LogError($"[GaussianSplatColliderBuilder] {lastError}", this);
                return false;
            }

            if (manifest == null || manifest.colliders == null || manifest.colliders.Length == 0)
            {
                lastError = "Collider manifest contains no primitives.";
                return false;
            }

            m_LoadedManifest = manifest;
            ClearColliders();

            var containerGo = new GameObject(kContainerName);
            containerGo.layer = 0;
            containerGo.transform.SetParent(transform, false);
            containerGo.transform.localPosition = Vector3.zero;
            containerGo.transform.localRotation = Quaternion.identity;
            containerGo.transform.localScale = Vector3.one;
            containerGo.isStatic = true;

            int created = 0;
            for (int i = 0; i < manifest.colliders.Length; ++i)
            {
                var prim = manifest.colliders[i];
                if (prim == null) continue;
                if (!m_IncludeCeiling && string.Equals(prim.category, "ceiling", StringComparison.OrdinalIgnoreCase))
                    continue;

                string childName = string.IsNullOrEmpty(prim.name) ? $"Collider_{i:00}" : prim.name;
                var child = new GameObject(childName);
                child.layer = GetLayerForCategory(prim.category);
                child.isStatic = true;
                child.transform.SetParent(containerGo.transform, false);
                child.transform.localPosition = prim.GetCenter();
                child.transform.localRotation = prim.GetRotation();
                child.transform.localScale = Vector3.one;

                string pType = (prim.type ?? "box").ToLowerInvariant();
                Collider col;
                switch (pType)
                {
                    case "sphere":
                    {
                        var sc = child.AddComponent<SphereCollider>();
                        sc.center = Vector3.zero;
                        sc.radius = Mathf.Max(0.05f, prim.radius);
                        col = sc;
                        break;
                    }
                    case "capsule":
                    {
                        var cc = child.AddComponent<CapsuleCollider>();
                        cc.center = Vector3.zero;
                        cc.direction = 1;
                        cc.radius = Mathf.Max(0.05f, prim.radius);
                        cc.height = Mathf.Max(cc.radius * 2f, prim.height);
                        col = cc;
                        break;
                    }
                    default:
                    {
                        var bc = child.AddComponent<BoxCollider>();
                        bc.center = Vector3.zero;
                        Vector3 sz = prim.GetSize();
                        bc.size = new Vector3(
                            Mathf.Max(0.05f, sz.x),
                            Mathf.Max(0.05f, sz.y),
                            Mathf.Max(0.05f, sz.z));
                        col = bc;
                        break;
                    }
                }

                if (m_PhysicsMaterial != null)
                    col.sharedMaterial = m_PhysicsMaterial;
                created++;
            }

            Debug.Log($"[GaussianSplatColliderBuilder] Built {created} primitive colliders on '{name}' (floor={manifest.floorY:F2}m, ceiling={manifest.ceilingY:F2}m).", this);
            return true;
        }

        /// <summary>
        /// Serializes the current child colliders under GeneratedColliders back to a .colliders.json string
        /// (useful for exporting manually-edited scene colliders).
        /// </summary>
        public string ExportCurrentCollidersToJson()
        {
            var container = transform.Find(kContainerName);
            var list = new List<GaussianSplatColliderPrimitive>();
            if (container != null)
            {
                for (int i = 0; i < container.childCount; ++i)
                {
                    var child = container.GetChild(i);
                    string cat = "wall";
                    if (child.gameObject.layer == m_GroundLayer && child.name.StartsWith("Floor", StringComparison.OrdinalIgnoreCase))
                        cat = "floor";
                    else if (child.name.StartsWith("Ceiling", StringComparison.OrdinalIgnoreCase))
                        cat = "ceiling";
                    else if (child.gameObject.layer == m_ObstacleLayer && m_ObstacleLayer != m_WallLayer)
                        cat = "obstacle";
                    else if (child.name.StartsWith("Obstacle", StringComparison.OrdinalIgnoreCase) || child.name.StartsWith("Pillar", StringComparison.OrdinalIgnoreCase))
                        cat = "obstacle";

                    var prim = new GaussianSplatColliderPrimitive
                    {
                        name = child.name,
                        category = cat,
                        center = new[] { child.localPosition.x, child.localPosition.y, child.localPosition.z },
                        rotationEuler = new[] { child.localEulerAngles.x, child.localEulerAngles.y, child.localEulerAngles.z },
                        size = new[] { 1f, 1f, 1f },
                    };

                    if (child.TryGetComponent<BoxCollider>(out var bc))
                    {
                        prim.type = "box";
                        Vector3 worldCenter = child.localPosition + child.localRotation * Vector3.Scale(bc.center, child.localScale);
                        Vector3 scaledSize = Vector3.Scale(bc.size, child.localScale);
                        prim.center = new[] { worldCenter.x, worldCenter.y, worldCenter.z };
                        prim.size = new[] { Mathf.Abs(scaledSize.x), Mathf.Abs(scaledSize.y), Mathf.Abs(scaledSize.z) };
                    }
                    else if (child.TryGetComponent<SphereCollider>(out var sc))
                    {
                        prim.type = "sphere";
                        prim.radius = sc.radius * Mathf.Max(Mathf.Abs(child.localScale.x), Mathf.Abs(child.localScale.y), Mathf.Abs(child.localScale.z));
                    }
                    else if (child.TryGetComponent<CapsuleCollider>(out var cc))
                    {
                        prim.type = "capsule";
                        prim.radius = cc.radius * Mathf.Max(Mathf.Abs(child.localScale.x), Mathf.Abs(child.localScale.z));
                        prim.height = cc.height * Mathf.Abs(child.localScale.y);
                    }
                    else
                    {
                        continue;
                    }
                    list.Add(prim);
                }
            }

            var manifest = new GaussianSplatColliderManifest
            {
                version = 1,
                coordinateSystem = "unity_lh_yup",
                floorY = m_LoadedManifest != null ? m_LoadedManifest.floorY : 0f,
                ceilingY = m_LoadedManifest != null ? m_LoadedManifest.ceilingY : 3.5f,
                suggestedSpawnPoint = m_LoadedManifest != null ? m_LoadedManifest.suggestedSpawnPoint : new[] { 0f, 0f, 0f },
                suggestedSpawnClearance = m_LoadedManifest != null ? m_LoadedManifest.suggestedSpawnClearance : 0f,
                colliders = list.ToArray(),
            };
            return JsonUtility.ToJson(manifest, true);
        }

        public void ClearColliders()
        {
            var existing = transform.Find(kContainerName);
            if (existing != null)
            {
                if (Application.isPlaying)
                    Destroy(existing.gameObject);
                else
                    DestroyImmediate(existing.gameObject);
            }
        }

        public bool TryGetWorldSuggestedSpawn(out Vector3 worldPos)
        {
            if (m_LoadedManifest != null && m_LoadedManifest.TryGetSuggestedSpawn(out Vector3 localPos))
            {
                worldPos = transform.TransformPoint(localPos);
                return true;
            }
            worldPos = transform.position;
            return false;
        }

        private void OnDrawGizmos()
        {
            if (m_DrawGizmos && !m_DrawGizmosOnlyWhenSelected)
                DrawColliderGizmos();
        }

        private void OnDrawGizmosSelected()
        {
            if (m_DrawGizmos && m_DrawGizmosOnlyWhenSelected)
                DrawColliderGizmos();
        }

        private void DrawColliderGizmos()
        {
            var container = transform.Find(kContainerName);
            if (container == null) return;

            Matrix4x4 prevMatrix = Gizmos.matrix;
            for (int i = 0; i < container.childCount; ++i)
            {
                var child = container.GetChild(i);
                string n = child.name;
                int layer = child.gameObject.layer;

                Color wireCol;
                if (n.StartsWith("Floor", StringComparison.OrdinalIgnoreCase) || (layer == m_GroundLayer && m_GroundLayer != m_WallLayer && !n.StartsWith("Wall", StringComparison.OrdinalIgnoreCase)))
                    wireCol = new Color(0.25f, 0.65f, 1f, 0.9f);
                else if (n.StartsWith("Ceiling", StringComparison.OrdinalIgnoreCase))
                    wireCol = new Color(0.35f, 0.85f, 1f, 0.45f);
                else if ((layer == m_ObstacleLayer && m_ObstacleLayer != m_WallLayer) || n.StartsWith("Obstacle", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Pillar", StringComparison.OrdinalIgnoreCase))
                    wireCol = new Color(1f, 0.65f, 0.2f, 0.9f);
                else
                    wireCol = new Color(0.2f, 0.95f, 0.45f, 0.9f);

                Color fillCol = new Color(wireCol.r, wireCol.g, wireCol.b, m_GizmoFillAlpha);
                Gizmos.matrix = child.localToWorldMatrix;

                if (child.TryGetComponent<BoxCollider>(out var bc))
                {
                    if (m_GizmoFillAlpha > 0.001f)
                    {
                        Gizmos.color = fillCol;
                        Gizmos.DrawCube(bc.center, bc.size);
                    }
                    Gizmos.color = wireCol;
                    Gizmos.DrawWireCube(bc.center, bc.size);
                }
                else if (child.TryGetComponent<SphereCollider>(out var sc))
                {
                    if (m_GizmoFillAlpha > 0.001f)
                    {
                        Gizmos.color = fillCol;
                        Gizmos.DrawSphere(sc.center, sc.radius);
                    }
                    Gizmos.color = wireCol;
                    Gizmos.DrawWireSphere(sc.center, sc.radius);
                }
                else if (child.TryGetComponent<CapsuleCollider>(out var cc))
                {
                    Gizmos.color = wireCol;
                    float halfCylinder = Mathf.Max(0f, cc.height * 0.5f - cc.radius);
                    Vector3 top = cc.center + Vector3.up * halfCylinder;
                    Vector3 bot = cc.center - Vector3.up * halfCylinder;
                    Gizmos.DrawWireSphere(top, cc.radius);
                    Gizmos.DrawWireSphere(bot, cc.radius);
                    Gizmos.DrawLine(top + Vector3.right * cc.radius, bot + Vector3.right * cc.radius);
                    Gizmos.DrawLine(top - Vector3.right * cc.radius, bot - Vector3.right * cc.radius);
                    Gizmos.DrawLine(top + Vector3.forward * cc.radius, bot + Vector3.forward * cc.radius);
                    Gizmos.DrawLine(top - Vector3.forward * cc.radius, bot - Vector3.forward * cc.radius);
                }
            }

            if (TryGetWorldSuggestedSpawn(out Vector3 spawnWorld))
            {
                Gizmos.matrix = Matrix4x4.identity;
                Gizmos.color = Color.red;
                Gizmos.DrawWireSphere(spawnWorld + Vector3.up * 0.8f, 0.3f);
                Gizmos.DrawLine(spawnWorld, spawnWorld + Vector3.up * 1.6f);
            }

            Gizmos.matrix = prevMatrix;
        }
    }
}
