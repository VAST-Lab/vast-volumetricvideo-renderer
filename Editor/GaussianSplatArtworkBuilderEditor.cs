// SPDX-License-Identifier: MIT
using System;
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    [CustomEditor(typeof(GaussianSplatArtworkBuilder))]
    public class GaussianSplatArtworkBuilderEditor : UnityEditor.Editor
    {
        private SerializedProperty _propJsonAsset;
        private SerializedProperty _propJsonPath;
        private SerializedProperty _propMaterialMode;
        private SerializedProperty _propSaveAssets;
        private SerializedProperty _propAssetsFolder;
        private SerializedProperty _propDrawGizmos;
        private SerializedProperty _propDrawOnlySelected;

        private void OnEnable()
        {
            _propJsonAsset = serializedObject.FindProperty("_metadataJsonAsset");
            _propJsonPath = serializedObject.FindProperty("_metadataJsonPath");
            _propMaterialMode = serializedObject.FindProperty("_materialMode");
            _propSaveAssets = serializedObject.FindProperty("_saveAssetsInProject");
            _propAssetsFolder = serializedObject.FindProperty("_generatedAssetsFolder");
            _propDrawGizmos = serializedObject.FindProperty("_drawGizmos");
            _propDrawOnlySelected = serializedObject.FindProperty("_drawGizmosOnlyWhenSelected");
        }

        public override void OnInspectorGUI()
        {
            var builder = (GaussianSplatArtworkBuilder)target;
            serializedObject.Update();

            GUILayout.Label("Hybrid Metadata Source", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(_propJsonAsset, new GUIContent("Metadata TextAsset"));

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PropertyField(_propJsonPath, new GUIContent("Metadata JSON Path"));
            if (GUILayout.Button("Browse...", GUILayout.Width(76)))
            {
                string startDir = Application.dataPath;
                if (!string.IsNullOrWhiteSpace(_propJsonPath.stringValue))
                {
                    string existing = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(_propJsonPath.stringValue);
                    if (File.Exists(existing))
                        startDir = Path.GetDirectoryName(existing);
                }
                string picked = EditorUtility.OpenFilePanel("Select hybrid_metadata.json", startDir, "json");
                if (!string.IsNullOrEmpty(picked))
                {
                    _propJsonPath.stringValue = GaussianSplatPythonRunner.ToProjectRelativeOrAbsolute(picked);
                    GUI.FocusControl(null);
                }
            }
            EditorGUILayout.EndHorizontal();

            if (builder.TryGetComponent<GaussianSplatOptimizer>(out var opt) &&
                !string.IsNullOrWhiteSpace(opt.m_Settings.sourcePlyPath) &&
                GUILayout.Button("Auto-Detect Sibling hybrid_metadata.json"))
            {
                string found = GaussianSplatPythonRunner.TryFindSiblingHybridMetadata(opt.m_Settings.sourcePlyPath);
                if (!string.IsNullOrEmpty(found))
                {
                    _propJsonPath.stringValue = found;
                    GUI.FocusControl(null);
                }
                else
                {
                    EditorUtility.DisplayDialog("Not Found", "No sibling hybrid_metadata.json was found next to the source PLY.", "OK");
                }
            }

            EditorGUILayout.Space();
            GUILayout.Label("Material & Asset Settings", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(_propMaterialMode, new GUIContent("Material Mode"));
            EditorGUILayout.PropertyField(_propSaveAssets, new GUIContent("Save Assets In Project"));
            if (_propSaveAssets.boolValue)
            {
                EditorGUILayout.PropertyField(_propAssetsFolder, new GUIContent("Output Assets Folder"));
            }

            EditorGUILayout.Space();
            GUILayout.Label("Debug Visualization", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(_propDrawGizmos);
            if (_propDrawGizmos.boolValue)
                EditorGUILayout.PropertyField(_propDrawOnlySelected);

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space();
            GUILayout.Label("Actions", EditorStyles.boldLabel);

            using (new EditorGUI.DisabledScope(!builder.HasMetadataSource()))
            {
                if (GUILayout.Button("Rebuild Artworks From Metadata", GUILayout.Height(28)))
                {
                    Undo.RegisterFullObjectHierarchyUndo(builder.gameObject, "Rebuild Baked Artworks");
                    if (!BuildArtworksInEditor(builder, builder.MetadataJsonPath, null))
                    {
                        EditorUtility.DisplayDialog("Artwork Build Failed", builder.LastError ?? "Failed to build artworks.", "OK");
                    }
                }
            }

            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(builder.BakedArtworks.Count == 0))
            {
                if (GUILayout.Button("Realign Existing Artworks", GUILayout.Height(24)))
                {
                    Undo.RegisterFullObjectHierarchyUndo(builder.gameObject, "Realign Baked Artworks");
                    Matrix4x4 xform = ResolveTransformForBuilder(builder, null, null);
                    int count = builder.RealignArtworks(xform);
                    EditorUtility.SetDirty(builder.gameObject);
                    SceneView.RepaintAll();
                    Debug.Log($"[GaussianSplatArtworkBuilder] Realigned {count} artworks.", builder);
                }
            }

            if (GUILayout.Button("Clear Artworks", GUILayout.Height(24)))
            {
                Undo.RegisterFullObjectHierarchyUndo(builder.gameObject, "Clear Baked Artworks");
                builder.ClearArtworks();
                EditorUtility.SetDirty(builder.gameObject);
                SceneView.RepaintAll();
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(builder.LastError))
                EditorGUILayout.HelpBox(builder.LastError, MessageType.Warning);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Baked Artworks", builder.BuiltArtworkCount.ToString());
            string xformStatus = builder.HasUnityFromSource
                ? $"Captured (det = {MatrixDeterminant3x3(builder.UnityFromSource):F3})"
                : "Not Captured (fallback preset)";
            EditorGUILayout.LabelField("Alignment Transform", xformStatus);
        }

        public static bool BuildArtworksInEditor(
            GaussianSplatArtworkBuilder builder,
            string metadataPathOverride,
            Matrix4x4? explicitUnityFromSource)
        {
            if (builder == null)
                return false;

            string json = null;
            string metadataFullPath = null;

            string targetPath = !string.IsNullOrWhiteSpace(metadataPathOverride) ? metadataPathOverride : builder.MetadataJsonPath;
            if (!string.IsNullOrWhiteSpace(targetPath))
            {
                metadataFullPath = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(targetPath);
                if (File.Exists(metadataFullPath))
                {
                    json = File.ReadAllText(metadataFullPath);
                    builder.MetadataJsonPath = GaussianSplatPythonRunner.ToProjectRelativeOrAbsolute(metadataFullPath);
                }
            }

            if (string.IsNullOrEmpty(json) && builder.MetadataJsonAsset != null)
                json = builder.MetadataJsonAsset.text;

            if (string.IsNullOrWhiteSpace(json))
            {
                Debug.LogWarning("[GaussianSplatArtworkBuilder] Metadata JSON not found or empty.", builder);
                return false;
            }

            GaussianSplatArtworkManifest manifest = GaussianSplatArtworkManifest.FromJson(json);
            if (manifest == null)
            {
                Debug.LogError("[GaussianSplatArtworkBuilder] Failed to parse hybrid_metadata.json.", builder);
                return false;
            }

            Matrix4x4 xform = ResolveTransformForBuilder(builder, manifest, explicitUnityFromSource);
            string metadataDir = !string.IsNullOrEmpty(metadataFullPath) ? Path.GetDirectoryName(metadataFullPath) : null;

            bool saveAssets = builder.SaveAssetsInProject;
            string assetBaseFolder = ResolveUnityArtworkAssetsFolder(builder);
            string texFolder = $"{assetBaseFolder}/Textures";
            string meshFolder = $"{assetBaseFolder}/Meshes";
            string matFolder = $"{assetBaseFolder}/Materials";

            if (saveAssets)
            {
                EnsureUnityFolder(texFolder);
                EnsureUnityFolder(meshFolder);
                EnsureUnityFolder(matFolder);
            }

            bool ok = builder.RebuildFromMetadata(
                json,
                xform,
                entry => ResolveAndImportTexture(entry, metadataDir, saveAssets, texFolder),
                (entry, mesh) => saveAssets ? SaveMeshAsset(entry, mesh, meshFolder) : mesh,
                (entry, mat, isFront) => saveAssets ? SaveMaterialAsset(entry, mat, isFront, matFolder) : mat);

            if (ok)
            {
                if (saveAssets)
                    AssetDatabase.SaveAssets();
                EditorUtility.SetDirty(builder);
                EditorUtility.SetDirty(builder.gameObject);
                SceneView.RepaintAll();
            }

            return ok;
        }

        private static Matrix4x4 ResolveTransformForBuilder(
            GaussianSplatArtworkBuilder builder,
            GaussianSplatArtworkManifest manifest,
            Matrix4x4? explicitUnityFromSource)
        {
            if (explicitUnityFromSource.HasValue)
                return explicitUnityFromSource.Value;

            if (builder.TryGetComponent<GaussianSplatOptimizer>(out var opt) && opt.m_HasUnityFromSource)
                return opt.m_LastUnityFromSource;

            if (builder.HasUnityFromSource)
                return builder.UnityFromSource;

            if (manifest != null)
                return GaussianSplatArtworkManifest.GetDefaultMatrixForCoordinateSystem(manifest.GetSourceCoordinateSystem());

            return GaussianSplatArtworkManifest.GetDefaultMatrixForCoordinateSystem(GaussianSplatCoordinateSystem.RightHandedZUp);
        }

        private static Texture2D ResolveAndImportTexture(
            GaussianSplatArtworkEntry entry,
            string metadataDir,
            bool saveAssets,
            string targetTexFolder)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.TextureFront))
                return null;

            string srcPath = Path.IsPathRooted(entry.TextureFront)
                ? Path.GetFullPath(entry.TextureFront)
                : (!string.IsNullOrEmpty(metadataDir)
                    ? Path.GetFullPath(Path.Combine(metadataDir, entry.TextureFront))
                    : GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(entry.TextureFront));

            if (!File.Exists(srcPath))
            {
                Debug.LogWarning($"[GaussianSplatArtworkBuilder] Front texture not found for '{entry.Name}': {srcPath}");
                return null;
            }

            if (!saveAssets)
            {
                byte[] pngBytes = File.ReadAllBytes(srcPath);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, false);
                if (!ImageConversion.LoadImage(tex, pngBytes, false))
                {
                    UnityEngine.Object.DestroyImmediate(tex);
                    return null;
                }
                tex.name = Path.GetFileNameWithoutExtension(srcPath);
                tex.filterMode = FilterMode.Trilinear;
                tex.anisoLevel = 8;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.Apply(true, true);
                return tex;
            }

            string fileName = Path.GetFileName(srcPath);
            string destAssetRel = $"{targetTexFolder}/{fileName}";
            string destFullPath = GaussianSplatPythonRunner.ResolveProjectOrAbsolutePath(destAssetRel);

            if (!string.Equals(Path.GetFullPath(srcPath), Path.GetFullPath(destFullPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(srcPath, destFullPath, true);
            }

            AssetDatabase.ImportAsset(destAssetRel, ImportAssetOptions.ForceSynchronousImport);
            if (AssetImporter.GetAtPath(destAssetRel) is TextureImporter importer)
            {
                importer.textureType = TextureImporterType.Default;
                importer.sRGBTexture = true;
                importer.mipmapEnabled = true;
                importer.filterMode = FilterMode.Trilinear;
                importer.anisoLevel = 8;
                importer.wrapMode = TextureWrapMode.Clamp;
                importer.maxTextureSize = 4096;
                importer.SaveAndReimport();
            }

            return AssetDatabase.LoadAssetAtPath<Texture2D>(destAssetRel);
        }

        private static Mesh SaveMeshAsset(GaussianSplatArtworkEntry entry, Mesh mesh, string meshFolder)
        {
            string stem = SanitizeAssetStem(entry.Id, entry.Name);
            string assetPath = $"{meshFolder}/{stem}_Mesh.asset";
            if (AssetDatabase.LoadAssetAtPath<Mesh>(assetPath) != null)
                AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(mesh, assetPath);
            return AssetDatabase.LoadAssetAtPath<Mesh>(assetPath) ?? mesh;
        }

        private static Material SaveMaterialAsset(GaussianSplatArtworkEntry entry, Material mat, bool isFront, string matFolder)
        {
            string stem = SanitizeAssetStem(entry.Id, entry.Name);
            string suffix = isFront ? "Front" : "Side";
            string assetPath = $"{matFolder}/{stem}_{suffix}.mat";
            if (AssetDatabase.LoadAssetAtPath<Material>(assetPath) != null)
                AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(mat, assetPath);
            return AssetDatabase.LoadAssetAtPath<Material>(assetPath) ?? mat;
        }

        private static string ResolveUnityArtworkAssetsFolder(GaussianSplatArtworkBuilder builder)
        {
            string configured = builder.GeneratedAssetsFolder;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                string norm = configured.Trim().Replace('\\', '/').TrimEnd('/');
                if (norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) &&
                    !norm.StartsWith("Assets/StreamingAssets", StringComparison.OrdinalIgnoreCase))
                {
                    return norm;
                }
            }

            if (builder.TryGetComponent<GaussianSplatOptimizer>(out var opt) &&
                !string.IsNullOrWhiteSpace(opt.m_Settings.outputFolder))
            {
                string outFolder = opt.m_Settings.outputFolder.Trim().Replace('\\', '/').TrimEnd('/');
                string baseName = opt.m_Settings.GetEffectiveBaseName();
                if (outFolder.StartsWith("Assets", StringComparison.OrdinalIgnoreCase) &&
                    !outFolder.StartsWith("Assets/StreamingAssets", StringComparison.OrdinalIgnoreCase))
                {
                    return $"{outFolder}/{baseName}_Artworks";
                }
                return $"Assets/GaussianSplats/{baseName}_Artworks";
            }

            string goStem = SanitizeAssetStem(builder.gameObject.name, "SceneArtworks");
            return $"Assets/GaussianSplats/{goStem}_Artworks";
        }

        private static void EnsureUnityFolder(string assetRelativePath)
        {
            string norm = assetRelativePath.Replace('\\', '/').Trim('/');
            string[] parts = norm.Split('/');
            if (parts.Length == 0 || parts[0] != "Assets")
                return;

            string current = "Assets";
            for (int i = 1; i < parts.Length; i++)
            {
                string next = $"{current}/{parts[i]}";
                if (!AssetDatabase.IsValidFolder(next))
                    AssetDatabase.CreateFolder(current, parts[i]);
                current = next;
            }
        }

        private static string SanitizeAssetStem(string id, string name)
        {
            string raw = !string.IsNullOrWhiteSpace(id) ? id : name;
            if (string.IsNullOrWhiteSpace(raw))
                raw = "Artwork";
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < invalid.Length; i++)
                raw = raw.Replace(invalid[i], '_');
            return raw.Replace(' ', '_').Replace('/', '_').Replace('\\', '_');
        }

        private static float MatrixDeterminant3x3(Matrix4x4 m)
        {
            return m.m00 * (m.m11 * m.m22 - m.m12 * m.m21)
                 - m.m01 * (m.m10 * m.m22 - m.m12 * m.m20)
                 + m.m02 * (m.m10 * m.m21 - m.m11 * m.m20);
        }
    }
}
