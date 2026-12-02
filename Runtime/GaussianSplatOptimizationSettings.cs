// SPDX-License-Identifier: MIT
using System;
using UnityEngine;

namespace GaussianSplatting.Runtime
{
    public enum GaussianSplatOptimizationPreset
    {
        WebGPU = 0,
        Desktop = 1,
        Custom = 2,
    }

    public enum GaussianSplatFloaterCleanupMode
    {
        /// <summary>Only removes NaN/Inf and invisible splats below minOpacity. Preserves all large/distant structural splats.</summary>
        Off = 0,
        /// <summary>Drops extreme giant scale spikes and far outliers without voxel density stripping.</summary>
        Gentle = 1,
        /// <summary>Tighter bounds + voxel density floater stripping for very messy outdoor/raw scans.</summary>
        Aggressive = 2,
    }

    public enum GaussianSplatOutputAssetMode
    {
        /// <summary>Saves .spz inside Assets/ so Unity imports it as an embedded GaussianSplatAsset (recommended for WebGPU & Desktop builds).</summary>
        SplatAsset = 0,
        /// <summary>Saves .spz.bytes inside Assets/ as an embedded TextAsset (also bundles directly into builds).</summary>
        TextAssetBytes = 1,
        /// <summary>Saves .spz inside Assets/StreamingAssets/ and loads via FileOrUrl (useful for huge external/web-streamed files).</summary>
        StreamingAssets = 2,
    }

    /// <summary>
    /// Deterministic optimization, orientation, packaging, and interior collider generation settings.
    /// Stored on GaussianSplatOptimizer so developers can tweak parameters and re-generate directly in-scene.
    /// </summary>
    [Serializable]
    public class GaussianSplatOptimizationSettings
    {
        [Header("Source")]
        [Tooltip("Path to the source .ply file (project-relative or absolute).")]
        public string sourcePlyPath = "";

        [Header("Quality Preset")]
        public GaussianSplatOptimizationPreset preset = GaussianSplatOptimizationPreset.WebGPU;

        [Tooltip("Target splat count (0 = keep all splats after cleanup).")]
        public int targetSplats = 400000;

        [Range(0, 3)]
        [Tooltip("Spherical Harmonics degree to keep. Use 1+ to preserve reflections (0 disables view-dependent reflections).")]
        public int shDegree = 1;

        [Range(1, 19)]
        [Tooltip("Zstd compression level for SPZ v4 streams.")]
        public int zstdLevel = 9;

        [Header("Orientation & Floor Alignment")]
        [Tooltip("Source coordinate convention to bake into Unity Left-Handed Y-Up.")]
        public GaussianSplatCoordinateSystem coordinateSystem = GaussianSplatCoordinateSystem.RightHandedZUp;

        [Tooltip("Detect the flat interior floor via RANSAC and shift Y so the floor sits cleanly at Y = 0.")]
        public bool alignFloorToZero = true;

        [Tooltip("Remove slight floor plane tilt (< 8 deg) during floor alignment.")]
        public bool levelFloorTilt = true;

        [Tooltip("Automatically rotate the building around Y so major interior walls align with Unity's X and Z axes.")]
        public bool alignWallsToAxes = true;

        [Range(-180f, 180f)]
        [Tooltip("Manual Y-axis rotation offset (degrees) for the entire building, applied after axis alignment.")]
        public float buildingYawDeg = 0f;

        [Header("Cleanup (Optional)")]
        [Tooltip("Off preserves all large/far structural splats (recommended for interiors).")]
        public GaussianSplatFloaterCleanupMode cleanupMode = GaussianSplatFloaterCleanupMode.Off;

        [Range(0f, 0.25f)]
        [Tooltip("Drop nearly-invisible splats below this opacity (0 = disable opacity culling).")]
        public float minOpacity = 0.005f;

        [Tooltip("Max allowed splat scale in meters (only used when Cleanup Mode is Gentle or Aggressive).")]
        public float maxScale = 6.0f;

        [Tooltip("Spatial outlier margin in meters outside the core bounds (only used when Cleanup Mode is Gentle or Aggressive).")]
        public float outlierMargin = 8.0f;

        [Header("Unity Output Packaging")]
        [Tooltip("How the optimized SPZ v4 file is stored and referenced so WebGPU/Desktop builds include it.")]
        public GaussianSplatOutputAssetMode outputAssetMode = GaussianSplatOutputAssetMode.SplatAsset;

        [Tooltip("Asset output folder (e.g., Assets/GaussianSplats or Assets/StreamingAssets/Gallery).")]
        public string outputFolder = "Assets/GaussianSplats";

        [Tooltip("Output file name without extension (leave empty to auto-derive from PLY name + preset).")]
        public string outputAssetName = "";

        [Header("Interior Collider Generation")]
        public bool generateColliders = true;
        public bool includeCeiling = true;

        [Tooltip("Optional: also save a .colliders.json sidecar file next to the output asset (not required once baked in the scene).")]
        public bool saveSidecarJson = false;

        [Tooltip("Lower Y height (m) of the horizontal wall-detection slice.")]
        public float wallSliceMinY = 0.25f;

        [Tooltip("Upper Y height (m) of the horizontal wall-detection slice.")]
        public float wallSliceMaxY = 2.30f;

        [Tooltip("Maximum raw wall segments extracted before collinear/double-sided merging.")]
        public int maxWalls = 36;

        [Tooltip("2D occupancy grid cell size in meters.")]
        public float gridCellSize = 0.08f;

        [Header("Hybrid Baked Artworks (Optional)")]
        [Tooltip("Automatically import and align baked artwork meshes/textures from sibling hybrid_metadata.json.")]
        public bool importHybridArtworks = true;

        [Tooltip("Path to vast_hybrid_artworks hybrid_metadata.json (auto-detected next to pruned .ply when available).")]
        public string hybridMetadataPath = "";

        [Tooltip("Opaque URP material mode for baked artwork boxes (ZWrite On, Geometry queue).")]
        public GaussianSplatArtworkMaterialMode artworkMaterialMode = GaussianSplatArtworkMaterialMode.UrpUnlit;

        [Tooltip("Persist imported PNG textures, procedural meshes, and materials as Unity assets under Assets/.")]
        public bool saveArtworkAssetsInProject = true;

        public void ApplyPreset(GaussianSplatOptimizationPreset newPreset)
        {
            preset = newPreset;
            switch (newPreset)
            {
                case GaussianSplatOptimizationPreset.WebGPU:
                    targetSplats = 400000;
                    shDegree = 1;
                    zstdLevel = 9;
                    outputAssetMode = GaussianSplatOutputAssetMode.SplatAsset;
                    break;
                case GaussianSplatOptimizationPreset.Desktop:
                    targetSplats = 1750000;
                    shDegree = 2;
                    zstdLevel = 9;
                    outputAssetMode = GaussianSplatOutputAssetMode.SplatAsset;
                    break;
            }
        }

        public string GetEffectiveBaseName()
        {
            if (!string.IsNullOrWhiteSpace(outputAssetName))
                return outputAssetName.Trim();

            string stem = string.IsNullOrWhiteSpace(sourcePlyPath)
                ? "OptimizedSplat"
                : System.IO.Path.GetFileNameWithoutExtension(sourcePlyPath);

            string suffix = preset switch
            {
                GaussianSplatOptimizationPreset.WebGPU => "_webgpu",
                GaussianSplatOptimizationPreset.Desktop => "_desktop",
                _ => "_custom"
            };
            return stem + suffix;
        }

        public GaussianSplatOptimizationSettings Clone()
        {
            return (GaussianSplatOptimizationSettings)MemberwiseClone();
        }
    }
}
