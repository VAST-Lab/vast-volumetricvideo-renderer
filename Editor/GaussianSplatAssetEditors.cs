// SPDX-License-Identifier: MIT
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    internal static class GaussianSplatAssetDebugGUI
    {
        public static void DrawAssetSummary(GaussianSplatAsset asset)
        {
            if (asset == null)
            {
                EditorGUILayout.HelpBox("Asset has not been imported yet or is invalid.", MessageType.Warning);
                return;
            }

            GUILayout.Label("Gaussian Splat Asset Info", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.TextField("Format", $"SPZ v{asset.formatVersion}");
                EditorGUILayout.TextField("Splat Count", $"{asset.splatCount:N0}");
                EditorGUILayout.TextField("SH Degree", $"{asset.shDegree} ({(asset.shDegree > 0 ? "Reflections Enabled" : "Diffuse Only")})");
                EditorGUILayout.TextField("Compressed Size", $"{asset.dataSize / (1024.0 * 1024.0):F2} MiB ({asset.dataSize:N0} bytes)");

                int shCoeffs = (asset.shDegree + 1) * (asset.shDegree + 1) - 1;
                int shBytesPerSplat = GaussianUtils.GetSHDataSize(shCoeffs);
                int bytesPerSplat = 12 + 12 + 4 + shBytesPerSplat; // pos + other + color + sh
                long staticGpuBytes = (long)asset.splatCount * bytesPerSplat;
                long viewBufferBytes = (long)asset.splatCount * 28L;
                long shBufferBytes = (long)asset.splatCount * shBytesPerSplat;
                long totalGpuEst = staticGpuBytes + viewBufferBytes + (long)asset.splatCount * 16L; // + sort buffers

                EditorGUILayout.TextField("Static GPU Data", $"{staticGpuBytes / (1024.0 * 1024.0):F1} MiB ({bytesPerSplat} B/splat)");
                EditorGUILayout.TextField("Est. Runtime VRAM", $"{totalGpuEst / (1024.0 * 1024.0):F1} MiB (incl. view & sort buffers)");

                if (asset.bounds.size.sqrMagnitude > 1e-6f)
                {
                    Vector3 sz = asset.bounds.size;
                    EditorGUILayout.TextField("Local Bounds", $"{sz.x:F2} x {sz.y:F2} x {sz.z:F2} m");
                }
            }

            // WebGPU 128 MiB single-buffer safety check
            const long kWebGpuLimit = 134217728L;
            long maxSingleBuf = System.Math.Max((long)asset.splatCount * 28L,
                (long)asset.splatCount * GaussianUtils.GetSHDataSize((asset.shDegree + 1) * (asset.shDegree + 1) - 1));
            if (maxSingleBuf > kWebGpuLimit)
            {
                EditorGUILayout.HelpBox(
                    $"Max GPU buffer ({maxSingleBuf / (1024.0 * 1024.0):F1} MiB) exceeds the 128 MiB WebGPU buffer limit. Use the WebGPU preset (300K-500K splats, SH1) for browser builds.",
                    MessageType.Warning);
            }
            else if (asset.splatCount > 750000)
            {
                EditorGUILayout.HelpBox(
                    "Desktop-class splat count. Fits within WebGPU buffer limits, though 300K-500K splats is recommended for smooth browser frame rates.",
                    MessageType.Info);
            }
            else
            {
                EditorGUILayout.HelpBox("WebGPU & Desktop ready.", MessageType.Info);
            }
        }
    }

    /// <summary>
    /// Custom Inspector for .spz / .3dgs assets imported by GaussianSplatImporter.
    /// Replaces redundant import overrides with clear read-only asset & VRAM diagnostics.
    /// </summary>
    [CustomEditor(typeof(GaussianSplatImporter))]
    public class GaussianSplatImporterEditor : ScriptedImporterEditor
    {
        public override bool showImportedObject => false;

        public override void OnInspectorGUI()
        {
            var importer = target as GaussianSplatImporter;
            GaussianSplatAsset importedAsset = importer != null
                ? AssetDatabase.LoadAssetAtPath<GaussianSplatAsset>(importer.assetPath)
                : null;

            GaussianSplatAssetDebugGUI.DrawAssetSummary(importedAsset);

            EditorGUILayout.Space();
            if (GUILayout.Button("Open Splat Importer & Scene Setup..."))
            {
                GaussianSplatImporterWindow.ShowWindow();
            }

            ApplyRevertGUI();
        }
    }

    /// <summary>
    /// Custom Inspector when inspecting a GaussianSplatAsset ScriptableObject directly.
    /// </summary>
    [CustomEditor(typeof(GaussianSplatAsset))]
    public class GaussianSplatAssetEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            GaussianSplatAssetDebugGUI.DrawAssetSummary(target as GaussianSplatAsset);
        }
    }
}
