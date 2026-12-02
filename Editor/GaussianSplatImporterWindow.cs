// SPDX-License-Identifier: MIT
using System;
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GaussianSplatting.Editor
{
    /// <summary>
    /// Flexible Editor popup window for importing & optimizing 3DGS .ply files into Unity-aligned
    /// Zstd SPZ v4 assets (GaussianSplatAsset, TextAsset, or StreamingAssets), baking interior colliders
    /// across Ground / Wall / Obstacle layers, and attaching GaussianSplatOptimizer for fast in-scene iteration.
    /// </summary>
    public class GaussianSplatImporterWindow : EditorWindow
    {
        const string kMetaversePrefabPath = "Packages/com.vastlab.vast-metaverse-tools/Runtime/Prefabs/PF_MetaversePackage.prefab";
        const string kBlackSkyboxMaterialPath = "Packages/com.vastlab.vast-volumetricvideo-renderer/Materials/BlackSkybox.mat";

        GaussianSplatOptimizationSettings m_Settings = new();
        int m_GroundLayer = 0;
        int m_WallLayer = 0;
        int m_ObstacleLayer = 0;
        bool m_AddMetaversePlayerInNewScene = true;
        bool m_ShowAdvancedCollider;
        bool m_ShowPythonConfig;
        Vector2 m_ScrollPos;

        [MenuItem("Tools/Gaussian Splats/Splat Importer & Scene Setup")]
        public static void ShowWindow()
        {
            var win = GetWindow<GaussianSplatImporterWindow>("3DGS Importer & Setup");
            win.minSize = new Vector2(460f, 580f);
            win.Show();
        }

        void OnEnable()
        {
            AutoDetectLayers();
            if (string.IsNullOrEmpty(m_Settings.sourcePlyPath))
            {
                m_Settings.ApplyPreset(GaussianSplatOptimizationPreset.WebGPU);
            }
        }

        void AutoDetectLayers()
        {
            int ground = LayerMask.NameToLayer("Ground");
            m_GroundLayer = ground >= 0 ? ground : 0;

            int wall = LayerMask.NameToLayer("Wall");
            m_WallLayer = wall >= 0 ? wall : 0;

            int obstacle = LayerMask.NameToLayer("Obstacle");
            m_ObstacleLayer = obstacle >= 0 ? obstacle : m_WallLayer;
        }

        void OnGUI()
        {
            m_ScrollPos = EditorGUILayout.BeginScrollView(m_ScrollPos);

            EditorGUILayout.LabelField("3D Gaussian Splatting Importer & Scene Setup", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Converts a raw .ply into a Unity-aligned Zstd SPZ v4 asset, optionally bakes smoothed interior primitive colliders, and attaches a GaussianSplatOptimizer component so you can keep tuning settings in-scene.",
                MessageType.Info);

            DrawSourceSection();
            EditorGUILayout.Space(6);
            DrawPresetAndQualitySection();
            EditorGUILayout.Space(6);
            DrawOrientationAndCleanupSection();
            EditorGUILayout.Space(6);
            DrawPackagingSection();
            EditorGUILayout.Space(6);
            DrawColliderSection();
            EditorGUILayout.Space(6);
            DrawHybridArtworksSection();
            EditorGUILayout.Space(6);
            DrawPythonRunnerSection();

            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space(4);
            DrawActionButtons();
        }

        void DrawSourceSection()
        {
            GUILayout.Label("1. Source PLY File", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            EditorGUI.BeginChangeCheck();
            string typedPath = EditorGUILayout.TextField("PLY Path", m_Settings.sourcePlyPath);
            if (EditorGUI.EndChangeCheck())
            {
                m_Settings.sourcePlyPath = typedPath;
                AutoDetectSiblingHybridMetadata(clearIfMissing: false);
            }
            if (GUILayout.Button("Browse...", GUILayout.Width(80)))
            {
                string defaultDir = GaussianSplatPythonRunner.GetDefaultTestDataFolder();
                if (!string.IsNullOrWhiteSpace(m_Settings.sourcePlyPath))
                {
                    string existing = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(m_Settings.sourcePlyPath);
                    if (File.Exists(existing)) defaultDir = Path.GetDirectoryName(existing);
                }
                string picked = EditorUtility.OpenFilePanel("Select 3DGS .ply File", defaultDir, "ply");
                if (!string.IsNullOrEmpty(picked))
                {
                    m_Settings.sourcePlyPath = GaussianSplatPythonRunner.ToProjectRelativeOrAbsolute(picked);
                    AutoDetectSiblingHybridMetadata(clearIfMissing: true);
                    GUI.FocusControl(null);
                }
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrWhiteSpace(m_Settings.sourcePlyPath))
            {
                string full = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(m_Settings.sourcePlyPath);
                if (File.Exists(full))
                {
                    long bytes = new FileInfo(full).Length;
                    EditorGUILayout.LabelField("File Size", $"{bytes / (1024.0 * 1024.0):N1} MiB", EditorStyles.miniLabel);
                }
                else
                {
                    EditorGUILayout.HelpBox($"Source file not found: {full}", MessageType.Warning);
                }
            }
        }

        void DrawPresetAndQualitySection()
        {
            GUILayout.Label("2. Quality Preset & Compression", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("WebGPU Preset (400K, SH1)"))
            {
                m_Settings.ApplyPreset(GaussianSplatOptimizationPreset.WebGPU);
                GUI.FocusControl(null);
            }
            if (GUILayout.Button("Desktop Preset (1.75M, SH2)"))
            {
                m_Settings.ApplyPreset(GaussianSplatOptimizationPreset.Desktop);
                GUI.FocusControl(null);
            }
            if (GUILayout.Button("Full Quality (All, SH3)"))
            {
                m_Settings.preset = GaussianSplatOptimizationPreset.Custom;
                m_Settings.targetSplats = 0;
                m_Settings.shDegree = 3;
                GUI.FocusControl(null);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUI.BeginChangeCheck();
            var newPreset = (GaussianSplatOptimizationPreset)EditorGUILayout.EnumPopup("Active Preset", m_Settings.preset);
            if (EditorGUI.EndChangeCheck() && newPreset != m_Settings.preset)
            {
                if (newPreset == GaussianSplatOptimizationPreset.Custom)
                    m_Settings.preset = GaussianSplatOptimizationPreset.Custom;
                else
                    m_Settings.ApplyPreset(newPreset);
            }

            EditorGUI.BeginChangeCheck();
            m_Settings.targetSplats = Mathf.Max(0, EditorGUILayout.IntField(
                new GUIContent("Target Splats (0 = All)", "Number of highest-importance splats to keep. 300K-500K recommended for WebGPU; 1.5M-2M for Desktop."),
                m_Settings.targetSplats));
            m_Settings.shDegree = EditorGUILayout.IntSlider(
                new GUIContent("SH Degree (Reflections)", "1 = fast reflections (WebGPU), 2 = high-quality reflections (Desktop), 3 = full SH, 0 = diffuse only."),
                m_Settings.shDegree, 0, 3);
            m_Settings.zstdLevel = EditorGUILayout.IntSlider("Zstd Compression Level", m_Settings.zstdLevel, 1, 19);
            if (EditorGUI.EndChangeCheck() && m_Settings.preset != GaussianSplatOptimizationPreset.Custom)
            {
                // Keep preset label unless user explicitly diverges significantly; easy to re-click preset
            }
        }

        void DrawOrientationAndCleanupSection()
        {
            GUILayout.Label("3. Orientation & Floater Cleanup", EditorStyles.boldLabel);
            m_Settings.coordinateSystem = (GaussianSplatCoordinateSystem)EditorGUILayout.EnumPopup(
                new GUIContent("Source Coordinate System", "RightHandedZUp for GalleryTest / Blender / LiDAR; RightHandedYDown for COLMAP; RightHandedYUp for SPZ/SuperSplat."),
                m_Settings.coordinateSystem);

            m_Settings.alignFloorToZero = EditorGUILayout.Toggle(
                new GUIContent("Auto-Align Floor To Y=0", "Detects the flat interior floor via RANSAC and places it at local Y = 0."),
                m_Settings.alignFloorToZero);
            if (m_Settings.alignFloorToZero)
            {
                EditorGUI.indentLevel++;
                m_Settings.levelFloorTilt = EditorGUILayout.Toggle("Level Small Floor Tilt", m_Settings.levelFloorTilt);
                EditorGUI.indentLevel--;
            }

            m_Settings.alignWallsToAxes = EditorGUILayout.Toggle(
                new GUIContent("Auto-Align Walls To X/Z", "Detects dominant Manhattan wall orientation and rotates the building square to Unity's X and Z axes."),
                m_Settings.alignWallsToAxes);
            m_Settings.buildingYawDeg = EditorGUILayout.Slider(
                new GUIContent("Building Rotation Y (deg)", "Optional manual rotation offset for the entire building around Y."),
                m_Settings.buildingYawDeg, -180f, 180f);

            m_Settings.cleanupMode = (GaussianSplatFloaterCleanupMode)EditorGUILayout.EnumPopup(
                new GUIContent("Floater Cleanup", "Off (recommended for interiors) keeps all large/distant floor & wall splats. Gentle drops extreme spikes only. Aggressive adds voxel defloating."),
                m_Settings.cleanupMode);
            m_Settings.minOpacity = EditorGUILayout.Slider(
                new GUIContent("Min Opacity Cutoff", "Splats below this alpha are removed (0 = keep all)."),
                m_Settings.minOpacity, 0f, 0.2f);
            if (m_Settings.cleanupMode != GaussianSplatFloaterCleanupMode.Off)
            {
                EditorGUI.indentLevel++;
                m_Settings.maxScale = EditorGUILayout.FloatField("Max Splat Scale (m)", m_Settings.maxScale);
                m_Settings.outlierMargin = EditorGUILayout.FloatField("Outlier Box Margin (m)", m_Settings.outlierMargin);
                EditorGUI.indentLevel--;
            }
        }

        void DrawPackagingSection()
        {
            GUILayout.Label("4. Unity Build Packaging", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            m_Settings.outputAssetMode = (GaussianSplatOutputAssetMode)EditorGUILayout.EnumPopup(
                new GUIContent("Output Asset Mode", "SplatAsset & TextAssetBytes embed directly inside WebGPU/Desktop builds. StreamingAssets loads externally at runtime."),
                m_Settings.outputAssetMode);
            if (EditorGUI.EndChangeCheck())
            {
                if (m_Settings.outputAssetMode == GaussianSplatOutputAssetMode.StreamingAssets &&
                    !m_Settings.outputFolder.StartsWith("Assets/StreamingAssets", StringComparison.OrdinalIgnoreCase))
                {
                    m_Settings.outputFolder = "Assets/StreamingAssets/Gallery";
                }
                else if (m_Settings.outputAssetMode != GaussianSplatOutputAssetMode.StreamingAssets &&
                         m_Settings.outputFolder.StartsWith("Assets/StreamingAssets", StringComparison.OrdinalIgnoreCase))
                {
                    m_Settings.outputFolder = "Assets/GaussianSplats";
                }
            }

            m_Settings.outputFolder = EditorGUILayout.TextField("Output Folder", m_Settings.outputFolder);
            m_Settings.outputAssetName = EditorGUILayout.TextField(
                new GUIContent("Output Name (Optional)", "Leave blank to auto-name from PLY + preset."),
                m_Settings.outputAssetName);

            string previewPath = GaussianSplatPythonRunner.GetExpectedOutputFilePath(m_Settings);
            EditorGUILayout.LabelField("Will Write", previewPath, EditorStyles.miniLabel);
        }

        void DrawColliderSection()
        {
            GUILayout.Label("5. Automatic Interior Colliders", EditorStyles.boldLabel);
            m_Settings.generateColliders = EditorGUILayout.Toggle("Generate & Bake Colliders", m_Settings.generateColliders);
            if (m_Settings.generateColliders)
            {
                EditorGUI.indentLevel++;
                m_GroundLayer = EditorGUILayout.LayerField(new GUIContent("Ground Layer", "Floor collider layer (player ground checks)."), m_GroundLayer);
                m_WallLayer = EditorGUILayout.LayerField(new GUIContent("Wall Layer", "Wall & Ceiling layer (blocks player + camera)."), m_WallLayer);
                m_ObstacleLayer = EditorGUILayout.LayerField(new GUIContent("Obstacle Layer", "Obstacle layer (blocks movement, free camera)."), m_ObstacleLayer);
                m_Settings.includeCeiling = EditorGUILayout.Toggle("Include Ceiling Collider", m_Settings.includeCeiling);
                m_Settings.saveSidecarJson = EditorGUILayout.Toggle(
                    new GUIContent("Save Optional .colliders.json", "Not required once baked into the scene/prefab. Enable only if you want a reusable JSON file."),
                    m_Settings.saveSidecarJson);

                m_ShowAdvancedCollider = EditorGUILayout.Foldout(m_ShowAdvancedCollider, "Advanced Wall Detection Settings", true);
                if (m_ShowAdvancedCollider)
                {
                    EditorGUI.indentLevel++;
                    m_Settings.wallSliceMinY = EditorGUILayout.FloatField("Wall Slice Min Y (m)", m_Settings.wallSliceMinY);
                    m_Settings.wallSliceMaxY = EditorGUILayout.FloatField("Wall Slice Max Y (m)", m_Settings.wallSliceMaxY);
                    m_Settings.maxWalls = EditorGUILayout.IntSlider("Max Raw Walls", m_Settings.maxWalls, 8, 80);
                    m_Settings.gridCellSize = EditorGUILayout.Slider("Grid Cell Size (m)", m_Settings.gridCellSize, 0.04f, 0.20f);
                    EditorGUI.indentLevel--;
                }
                EditorGUI.indentLevel--;
            }

            m_AddMetaversePlayerInNewScene = EditorGUILayout.Toggle("Include Player Package (New Scene)", m_AddMetaversePlayerInNewScene);
        }

        void AutoDetectSiblingHybridMetadata(bool clearIfMissing)
        {
            string found = GaussianSplatPythonRunner.TryFindSiblingHybridMetadata(m_Settings.sourcePlyPath);
            if (!string.IsNullOrEmpty(found))
            {
                m_Settings.hybridMetadataPath = found;
                m_Settings.importHybridArtworks = true;
                string full = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(found);
                if (File.Exists(full))
                {
                    var manifest = GaussianSplatArtworkManifest.FromJson(File.ReadAllText(full));
                    if (manifest != null)
                        m_Settings.coordinateSystem = manifest.GetSourceCoordinateSystem();
                }
            }
            else if (clearIfMissing)
            {
                m_Settings.hybridMetadataPath = "";
            }
        }

        void DrawHybridArtworksSection()
        {
            GUILayout.Label("6. Hybrid Baked Artworks (Optional)", EditorStyles.boldLabel);
            m_Settings.importHybridArtworks = EditorGUILayout.Toggle(
                new GUIContent("Import Hybrid Artworks", "Automatically builds reflection-safe planar artwork boxes and textures from hybrid_metadata.json."),
                m_Settings.importHybridArtworks);

            if (!m_Settings.importHybridArtworks)
                return;

            EditorGUI.indentLevel++;
            EditorGUILayout.BeginHorizontal();
            m_Settings.hybridMetadataPath = EditorGUILayout.TextField(
                new GUIContent("Metadata JSON", "Path to vast_hybrid_artworks hybrid_metadata.json."),
                m_Settings.hybridMetadataPath);
            if (GUILayout.Button("Browse...", GUILayout.Width(72)))
            {
                string startDir = Application.dataPath;
                if (!string.IsNullOrWhiteSpace(m_Settings.hybridMetadataPath))
                {
                    string existing = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(m_Settings.hybridMetadataPath);
                    if (File.Exists(existing)) startDir = Path.GetDirectoryName(existing);
                }
                else if (!string.IsNullOrWhiteSpace(m_Settings.sourcePlyPath))
                {
                    string plyFull = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(m_Settings.sourcePlyPath);
                    if (File.Exists(plyFull)) startDir = Path.GetDirectoryName(plyFull);
                }
                string picked = EditorUtility.OpenFilePanel("Select hybrid_metadata.json", startDir, "json");
                if (!string.IsNullOrEmpty(picked))
                {
                    m_Settings.hybridMetadataPath = GaussianSplatPythonRunner.ToProjectRelativeOrAbsolute(picked);
                    GUI.FocusControl(null);
                }
            }
            if (GUILayout.Button("Auto", GUILayout.Width(46)))
            {
                AutoDetectSiblingHybridMetadata(clearIfMissing: false);
                GUI.FocusControl(null);
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrWhiteSpace(m_Settings.hybridMetadataPath))
            {
                string metaFull = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(m_Settings.hybridMetadataPath);
                if (!File.Exists(metaFull))
                {
                    EditorGUILayout.HelpBox($"Hybrid metadata JSON not found: {metaFull}", MessageType.Warning);
                }
                else
                {
                    EditorGUILayout.LabelField("Metadata", $"Ready ({Path.GetFileName(metaFull)})", EditorStyles.miniLabel);
                }
            }

            m_Settings.artworkMaterialMode = (GaussianSplatArtworkMaterialMode)EditorGUILayout.EnumPopup(
                new GUIContent("Artwork Material Mode", "Opaque URP material used for baked artwork boxes (ZWrite On, Geometry queue)."),
                m_Settings.artworkMaterialMode);
            m_Settings.saveArtworkAssetsInProject = EditorGUILayout.Toggle(
                new GUIContent("Save Assets In Project", "Imports PNG textures (sRGB, mipmaps, trilinear) and persists meshes/materials under Assets/."),
                m_Settings.saveArtworkAssetsInProject);
            EditorGUI.indentLevel--;
        }

        void DrawPythonRunnerSection()
        {
            bool found = GaussianSplatPythonRunner.TryResolvePythonRunner(out _, out _, out string desc);
            m_ShowPythonConfig = EditorGUILayout.Foldout(m_ShowPythonConfig, $"Python Runner: {desc}", true);
            if (!found)
            {
                EditorGUILayout.HelpBox("No `uv` or `python` executable found on PATH. Install uv or set a custom executable path below.", MessageType.Error);
            }
            if (m_ShowPythonConfig)
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.BeginHorizontal();
                string custom = GaussianSplatPythonRunner.CustomExecutablePath;
                string newCustom = EditorGUILayout.TextField("Custom uv / python", custom);
                if (newCustom != custom)
                    GaussianSplatPythonRunner.CustomExecutablePath = newCustom;
                if (GUILayout.Button("Clear", GUILayout.Width(54)))
                {
                    GaussianSplatPythonRunner.CustomExecutablePath = "";
                    GUI.FocusControl(null);
                }
                EditorGUILayout.EndHorizontal();
                EditorGUI.indentLevel--;
            }
        }

        void DrawActionButtons()
        {
            bool hasSource = !string.IsNullOrWhiteSpace(m_Settings.sourcePlyPath) &&
                             File.Exists(GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(m_Settings.sourcePlyPath));

            using (new EditorGUI.DisabledScope(!hasSource))
            {
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Add to Current Scene", GUILayout.Height(32)))
                {
                    ExecuteImport(createNewScene: false, assetOnly: false);
                }
                if (GUILayout.Button("Create New Scene...", GUILayout.Height(32)))
                {
                    ExecuteImport(createNewScene: true, assetOnly: false);
                }
                EditorGUILayout.EndHorizontal();

                if (GUILayout.Button("Optimize Asset Only (No Scene Object)", GUILayout.Height(24)))
                {
                    ExecuteImport(createNewScene: false, assetOnly: true);
                }
            }
        }

        void ExecuteImport(bool createNewScene, bool assetOnly)
        {
            string sceneSavePath = null;
            if (createNewScene)
            {
                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                    return;

                string defaultSceneName = m_Settings.GetEffectiveBaseName() + "_Scene";
                sceneSavePath = EditorUtility.SaveFilePanelInProject(
                    "Save New Splat Scene",
                    defaultSceneName,
                    "unity",
                    "Choose where to save the new Unity scene.",
                    "Assets/Scenes");
                if (string.IsNullOrEmpty(sceneSavePath))
                    return;
            }

            if (assetOnly)
            {
                if (!GaussianSplatPythonRunner.RunOptimizationAndAssign(m_Settings, null, null, out string outPath, out string err))
                {
                    EditorUtility.DisplayDialog("Optimization Failed", err, "OK");
                    return;
                }
                EditorUtility.DisplayDialog("Optimization Complete", $"Generated optimized SPZ v4:\n{outPath}", "OK");
                return;
            }

            Scene targetScene;
            if (createNewScene)
            {
                targetScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                var blackSkybox = AssetDatabase.LoadAssetAtPath<Material>(kBlackSkyboxMaterialPath);
                if (blackSkybox != null)
                {
                    RenderSettings.skybox = blackSkybox;
                }

                var lightGo = new GameObject("Directional Light");
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.color = new Color(1f, 0.96f, 0.88f);
                light.intensity = 1f;
                lightGo.transform.position = new Vector3(0f, 5f, 0f);
                lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            }
            else
            {
                targetScene = SceneManager.GetActiveScene();
            }

            // Create clean root GameObject at Identity transform
            string goName = m_Settings.GetEffectiveBaseName();
            var splatGo = new GameObject(goName);
            Undo.RegisterCreatedObjectUndo(splatGo, "Create Optimized Gaussian Splat");
            splatGo.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            splatGo.transform.localScale = Vector3.one;

            if (FindAnyObjectByType<GaussianSplatRenderingOptions>() == null)
            {
                var opts = splatGo.AddComponent<GaussianSplatRenderingOptions>();
                opts.m_Transparency = TransparencyMode.SortedBlended;
                opts.m_SortingMode = SortingMode.Auto;
            }

            var renderer = splatGo.AddComponent<GaussianSplatRenderer>();
            var optimizer = splatGo.AddComponent<GaussianSplatOptimizer>();

            if (!GaussianSplatPythonRunner.RunOptimizationAndAssign(m_Settings, renderer, optimizer, out string spzFullPath, out string optErr))
            {
                EditorUtility.DisplayDialog("Optimization Failed", optErr, "OK");
                return;
            }

            Vector3 spawnPos = new Vector3(0f, 0.1f, 0f);
            if (m_Settings.generateColliders)
            {
                var colliderBuilder = splatGo.AddComponent<GaussianSplatColliderBuilder>();
                colliderBuilder.m_GroundLayer = m_GroundLayer;
                colliderBuilder.m_WallLayer = m_WallLayer;
                colliderBuilder.m_ObstacleLayer = m_ObstacleLayer;
                colliderBuilder.m_IncludeCeiling = m_Settings.includeCeiling;
                colliderBuilder.m_DrawGizmos = true;

                if (!GaussianSplatPythonRunner.RunColliderExtractionAndBake(m_Settings, spzFullPath, colliderBuilder, out Vector3 suggested, out string colErr))
                {
                    EditorUtility.DisplayDialog("Collider Extraction Warning", $"Splat was imported, but collider extraction failed:\n{colErr}", "OK");
                }
                else
                {
                    spawnPos = splatGo.transform.TransformPoint(suggested);
                }
            }

            if (m_Settings.importHybridArtworks && !string.IsNullOrWhiteSpace(m_Settings.hybridMetadataPath))
            {
                string metaFull = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(m_Settings.hybridMetadataPath);
                if (File.Exists(metaFull))
                {
                    var artworkBuilder = splatGo.AddComponent<GaussianSplatArtworkBuilder>();
                    artworkBuilder.MetadataJsonPath = m_Settings.hybridMetadataPath;
                    artworkBuilder.MaterialMode = m_Settings.artworkMaterialMode;
                    artworkBuilder.SaveAssetsInProject = m_Settings.saveArtworkAssetsInProject;

                    string baseOutFolder = (m_Settings.outputFolder ?? "Assets/GaussianSplats").Trim().Replace('\\', '/').TrimEnd('/');
                    if (!baseOutFolder.StartsWith("Assets", StringComparison.OrdinalIgnoreCase) ||
                        baseOutFolder.StartsWith("Assets/StreamingAssets", StringComparison.OrdinalIgnoreCase))
                    {
                        baseOutFolder = "Assets/GaussianSplats";
                    }
                    artworkBuilder.GeneratedAssetsFolder = $"{baseOutFolder}/{goName}_Artworks";

                    Matrix4x4? xform = optimizer.m_HasUnityFromSource ? (Matrix4x4?)optimizer.m_LastUnityFromSource : null;
                    if (!GaussianSplatArtworkBuilderEditor.BuildArtworksInEditor(artworkBuilder, metaFull, xform))
                    {
                        EditorUtility.DisplayDialog("Hybrid Artwork Import Warning", $"Splat was imported, but artwork build failed:\n{artworkBuilder.LastError}", "OK");
                    }
                }
            }

            if (createNewScene)
            {
                SetupNewScenePlayerOrCamera(spawnPos);
                EditorSceneManager.SaveScene(targetScene, sceneSavePath);
                AssetDatabase.Refresh();
            }

            Selection.activeGameObject = splatGo;
            if (SceneView.lastActiveSceneView != null)
            {
                SceneView.lastActiveSceneView.LookAt(spawnPos + new Vector3(0f, 1.5f, 0f), Quaternion.Euler(35f, 0f, 0f), 16f);
                SceneView.lastActiveSceneView.Repaint();
            }
        }

        void SetupNewScenePlayerOrCamera(Vector3 spawnPos)
        {
            if (m_AddMetaversePlayerInNewScene)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(kMetaversePrefabPath);
                if (prefab != null)
                {
                    var pkg = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                    pkg.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

                    bool movedSpawn = false;
                    foreach (var tr in pkg.GetComponentsInChildren<Transform>(true))
                    {
                        foreach (var c in tr.GetComponents<MonoBehaviour>())
                        {
                            if (c != null && c.GetType().Name == "PlayerSpawnPoint")
                            {
                                tr.position = spawnPos;
                                movedSpawn = true;
                            }
                        }
                    }

                    if (!movedSpawn)
                    {
                        var spawnType = Type.GetType("VastMetaverseTools.PlayerSpawnPoint, VastMetaverseTools.Runtime");
                        if (spawnType != null)
                        {
                            var spawnGo = new GameObject("PlayerSpawnPoint");
                            spawnGo.transform.position = spawnPos;
                            var spComp = spawnGo.AddComponent(spawnType);
                            var so = new SerializedObject(spComp);
                            var radiusProp = so.FindProperty("_radius");
                            if (radiusProp != null)
                            {
                                radiusProp.floatValue = 0.5f;
                                so.ApplyModifiedPropertiesWithoutUndo();
                            }
                        }
                        else
                        {
                            pkg.transform.position = spawnPos;
                        }
                    }
                    return;
                }
            }

            var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
            camGo.AddComponent<Camera>();
            camGo.AddComponent<AudioListener>();
            camGo.transform.position = spawnPos + new Vector3(0f, 1.6f, 0f);
        }
    }
}
