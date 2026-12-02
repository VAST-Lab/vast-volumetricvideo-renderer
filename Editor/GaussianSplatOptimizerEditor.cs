// SPDX-License-Identifier: MIT
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    /// <summary>
    /// Custom Inspector for GaussianSplatOptimizer enabling fast deterministic in-scene iteration
    /// on splat quality, floater cleanup, SH degree, build packaging, and automatic colliders.
    /// </summary>
    [CustomEditor(typeof(GaussianSplatOptimizer))]
    public class GaussianSplatOptimizerEditor : UnityEditor.Editor
    {
        SerializedProperty m_PropSettings;

        void OnEnable()
        {
            m_PropSettings = serializedObject.FindProperty("m_Settings");
        }

        public override void OnInspectorGUI()
        {
            var opt = (GaussianSplatOptimizer)target;
            serializedObject.Update();

            // Source PLY picker row
            var propSrc = m_PropSettings.FindPropertyRelative("sourcePlyPath");
            GUILayout.Label("Source PLY", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PropertyField(propSrc, new GUIContent("Source PLY Path"));
            if (GUILayout.Button("Browse...", GUILayout.Width(76)))
            {
                string startDir = GaussianSplatPythonRunner.GetDefaultTestDataFolder();
                if (!string.IsNullOrWhiteSpace(propSrc.stringValue))
                {
                    string existing = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(propSrc.stringValue);
                    if (File.Exists(existing)) startDir = Path.GetDirectoryName(existing);
                }
                string picked = EditorUtility.OpenFilePanel("Select Source PLY", startDir, "ply");
                if (!string.IsNullOrEmpty(picked))
                {
                    propSrc.stringValue = GaussianSplatPythonRunner.ToProjectRelativeOrAbsolute(picked);
                    string foundMeta = GaussianSplatPythonRunner.TryFindSiblingHybridMetadata(propSrc.stringValue);
                    if (!string.IsNullOrEmpty(foundMeta))
                    {
                        m_PropSettings.FindPropertyRelative("hybridMetadataPath").stringValue = foundMeta;
                        m_PropSettings.FindPropertyRelative("importHybridArtworks").boolValue = true;
                    }
                }
            }
            EditorGUILayout.EndHorizontal();

            // Quick Preset Buttons
            EditorGUILayout.Space();
            GUILayout.Label("Quality Presets & Tuning", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Apply WebGPU Preset (400K, SH1)"))
            {
                Undo.RecordObject(opt, "Apply WebGPU Preset");
                serializedObject.ApplyModifiedProperties();
                opt.m_Settings.ApplyPreset(GaussianSplatOptimizationPreset.WebGPU);
                EditorUtility.SetDirty(opt);
                serializedObject.Update();
            }
            if (GUILayout.Button("Apply Desktop Preset (1.75M, SH2)"))
            {
                Undo.RecordObject(opt, "Apply Desktop Preset");
                serializedObject.ApplyModifiedProperties();
                opt.m_Settings.ApplyPreset(GaussianSplatOptimizationPreset.Desktop);
                EditorUtility.SetDirty(opt);
                serializedObject.Update();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("preset"));
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("targetSplats"));
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("shDegree"));
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("zstdLevel"));

            EditorGUILayout.Space();
            GUILayout.Label("Orientation & Cleanup", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("coordinateSystem"));
            var propAlignFloor = m_PropSettings.FindPropertyRelative("alignFloorToZero");
            EditorGUILayout.PropertyField(propAlignFloor);
            if (propAlignFloor.boolValue)
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("levelFloorTilt"));
                EditorGUI.indentLevel--;
            }
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("alignWallsToAxes"), new GUIContent("Align Walls To X/Z Axes"));
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("buildingYawDeg"), new GUIContent("Building Rotation Y (deg)"));

            var propCleanup = m_PropSettings.FindPropertyRelative("cleanupMode");
            EditorGUILayout.PropertyField(propCleanup, new GUIContent("Floater Cleanup"));
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("minOpacity"));
            if ((GaussianSplatFloaterCleanupMode)propCleanup.enumValueIndex != GaussianSplatFloaterCleanupMode.Off)
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("maxScale"));
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("outlierMargin"));
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.Space();
            GUILayout.Label("Unity Build Packaging", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("outputAssetMode"), new GUIContent("Asset Mode"));
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("outputFolder"));
            EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("outputAssetName"));

            EditorGUILayout.Space();
            GUILayout.Label("Collider Extraction", EditorStyles.boldLabel);
            var propGenCols = m_PropSettings.FindPropertyRelative("generateColliders");
            EditorGUILayout.PropertyField(propGenCols);
            if (propGenCols.boolValue)
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("includeCeiling"));
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("saveSidecarJson"), new GUIContent("Save Optional .colliders.json"));
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("wallSliceMinY"));
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("wallSliceMaxY"));
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("maxWalls"));
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("gridCellSize"));
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.Space();
            GUILayout.Label("Hybrid Baked Artworks", EditorStyles.boldLabel);
            var propImportArt = m_PropSettings.FindPropertyRelative("importHybridArtworks");
            EditorGUILayout.PropertyField(propImportArt);
            if (propImportArt.boolValue)
            {
                EditorGUI.indentLevel++;
                var propMetaPath = m_PropSettings.FindPropertyRelative("hybridMetadataPath");
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.PropertyField(propMetaPath, new GUIContent("Metadata JSON"));
                if (GUILayout.Button("Browse...", GUILayout.Width(70)))
                {
                    string startDir = Application.dataPath;
                    if (!string.IsNullOrWhiteSpace(propMetaPath.stringValue))
                    {
                        string existing = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(propMetaPath.stringValue);
                        if (File.Exists(existing)) startDir = Path.GetDirectoryName(existing);
                    }
                    string picked = EditorUtility.OpenFilePanel("Select hybrid_metadata.json", startDir, "json");
                    if (!string.IsNullOrEmpty(picked))
                        propMetaPath.stringValue = GaussianSplatPythonRunner.ToProjectRelativeOrAbsolute(picked);
                }
                if (GUILayout.Button("Auto", GUILayout.Width(44)))
                {
                    string foundMeta = GaussianSplatPythonRunner.TryFindSiblingHybridMetadata(propSrc.stringValue);
                    if (!string.IsNullOrEmpty(foundMeta))
                        propMetaPath.stringValue = foundMeta;
                }
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("artworkMaterialMode"));
                EditorGUILayout.PropertyField(m_PropSettings.FindPropertyRelative("saveArtworkAssetsInProject"));
                EditorGUI.indentLevel--;
            }

            serializedObject.ApplyModifiedProperties();

            // Action Buttons
            EditorGUILayout.Space();
            GUILayout.Label("Iterate In Scene", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Regenerate Splat", GUILayout.Height(28)))
            {
                Regenerate(opt, runSplat: true, runColliders: false);
            }
            if (GUILayout.Button("Regenerate Colliders", GUILayout.Height(28)))
            {
                Regenerate(opt, runSplat: false, runColliders: true);
            }
            EditorGUILayout.EndHorizontal();

            if (GUILayout.Button("Regenerate Splat + Colliders", GUILayout.Height(30)))
            {
                Regenerate(opt, runSplat: true, runColliders: true);
            }

            if (opt.m_Settings.importHybridArtworks && !string.IsNullOrWhiteSpace(opt.m_Settings.hybridMetadataPath))
            {
                if (GUILayout.Button("Rebuild / Realign Hybrid Artworks", GUILayout.Height(26)))
                {
                    RebuildOrRealignArtworks(opt, forceRebuild: true);
                }
            }

            if (!string.IsNullOrEmpty(opt.m_LastOutputPath))
            {
                EditorGUILayout.Space();
                EditorGUILayout.HelpBox(
                    $"Last Output: {opt.m_LastOutputPath}\nSize: {opt.m_LastOutputBytes / (1024.0 * 1024.0):F2} MiB   |   Generated: {opt.m_LastGeneratedUtc}",
                    MessageType.None);
            }
        }

        static void Regenerate(GaussianSplatOptimizer opt, bool runSplat, bool runColliders)
        {
            var renderer = opt.GetComponent<GaussianSplatRenderer>();
            var colliderBuilder = opt.GetComponent<GaussianSplatColliderBuilder>();

            string outputFull = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(
                GaussianSplatPythonRunner.GetExpectedOutputFilePath(opt.m_Settings));

            if (runSplat)
            {
                if (!GaussianSplatPythonRunner.RunOptimizationAndAssign(opt.m_Settings, renderer, opt, out outputFull, out string err))
                {
                    EditorUtility.DisplayDialog("Splat Regeneration Failed", err, "OK");
                    return;
                }

                if (opt.m_Settings.importHybridArtworks && !string.IsNullOrWhiteSpace(opt.m_Settings.hybridMetadataPath))
                {
                    RebuildOrRealignArtworks(opt, forceRebuild: false);
                }
            }

            if (runColliders)
            {
                if (colliderBuilder == null)
                {
                    colliderBuilder = Undo.AddComponent<GaussianSplatColliderBuilder>(opt.gameObject);
                    colliderBuilder.AutoDetectProjectLayers();
                }

                string colInput = File.Exists(outputFull)
                    ? outputFull
                    : GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(opt.m_Settings.sourcePlyPath);

                Undo.RegisterFullObjectHierarchyUndo(opt.gameObject, "Regenerate Gaussian Splat Colliders");
                if (!GaussianSplatPythonRunner.RunColliderExtractionAndBake(opt.m_Settings, colInput, colliderBuilder, out _, out string err))
                {
                    EditorUtility.DisplayDialog("Collider Extraction Failed", err, "OK");
                }
            }
        }

        static void RebuildOrRealignArtworks(GaussianSplatOptimizer opt, bool forceRebuild)
        {
            string metaFull = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(opt.m_Settings.hybridMetadataPath);
            if (!File.Exists(metaFull))
                return;

            var artworkBuilder = opt.GetComponent<GaussianSplatArtworkBuilder>();
            if (artworkBuilder == null)
                artworkBuilder = Undo.AddComponent<GaussianSplatArtworkBuilder>(opt.gameObject);

            bool needsRebuild = forceRebuild
                || artworkBuilder.BuiltArtworkCount == 0
                || artworkBuilder.BakedArtworks.Count == 0
                || artworkBuilder.MaterialMode != opt.m_Settings.artworkMaterialMode
                || !string.Equals(artworkBuilder.MetadataJsonPath, opt.m_Settings.hybridMetadataPath, System.StringComparison.Ordinal);

            if (!needsRebuild && opt.m_HasUnityFromSource)
            {
                Undo.RegisterFullObjectHierarchyUndo(opt.gameObject, "Realign Hybrid Artworks");
                artworkBuilder.RealignArtworks(opt.m_LastUnityFromSource);
                EditorUtility.SetDirty(artworkBuilder);
                EditorUtility.SetDirty(opt.gameObject);
                SceneView.RepaintAll();
                return;
            }

            Undo.RegisterFullObjectHierarchyUndo(opt.gameObject, "Rebuild Hybrid Artworks");
            artworkBuilder.MetadataJsonPath = opt.m_Settings.hybridMetadataPath;
            artworkBuilder.MaterialMode = opt.m_Settings.artworkMaterialMode;
            artworkBuilder.SaveAssetsInProject = opt.m_Settings.saveArtworkAssetsInProject;

            string baseOutFolder = (opt.m_Settings.outputFolder ?? "Assets/GaussianSplats").Trim().Replace('\\', '/').TrimEnd('/');
            if (!baseOutFolder.StartsWith("Assets", System.StringComparison.OrdinalIgnoreCase) ||
                baseOutFolder.StartsWith("Assets/StreamingAssets", System.StringComparison.OrdinalIgnoreCase))
            {
                baseOutFolder = "Assets/GaussianSplats";
            }
            artworkBuilder.GeneratedAssetsFolder = $"{baseOutFolder}/{opt.m_Settings.GetEffectiveBaseName()}_Artworks";

            Matrix4x4? xform = opt.m_HasUnityFromSource ? (Matrix4x4?)opt.m_LastUnityFromSource : null;
            if (!GaussianSplatArtworkBuilderEditor.BuildArtworksInEditor(artworkBuilder, metaFull, xform))
            {
                EditorUtility.DisplayDialog("Hybrid Artwork Build Warning", artworkBuilder.LastError ?? "Failed to build hybrid artworks.", "OK");
            }
        }
    }
}
