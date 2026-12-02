// SPDX-License-Identifier: MIT
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    [CustomEditor(typeof(GaussianSplatColliderBuilder))]
    public class GaussianSplatColliderBuilderEditor : UnityEditor.Editor
    {
        SerializedProperty m_PropJsonAsset;
        SerializedProperty m_PropJsonPath;
        SerializedProperty m_PropBuildOnStart;
        SerializedProperty m_PropGroundLayer;
        SerializedProperty m_PropWallLayer;
        SerializedProperty m_PropObstacleLayer;
        SerializedProperty m_PropIncludeCeiling;
        SerializedProperty m_PropPhysicsMaterial;
        SerializedProperty m_PropDrawGizmos;
        SerializedProperty m_PropDrawOnlySelected;
        SerializedProperty m_PropGizmoAlpha;

        bool m_ShowJsonFoldout;

        void OnEnable()
        {
            m_PropJsonAsset = serializedObject.FindProperty("m_ColliderJsonAsset");
            m_PropJsonPath = serializedObject.FindProperty("m_ColliderJsonPath");
            m_PropBuildOnStart = serializedObject.FindProperty("m_BuildOnStartIfMissing");
            m_PropGroundLayer = serializedObject.FindProperty("m_GroundLayer");
            m_PropWallLayer = serializedObject.FindProperty("m_WallLayer");
            m_PropObstacleLayer = serializedObject.FindProperty("m_ObstacleLayer");
            m_PropIncludeCeiling = serializedObject.FindProperty("m_IncludeCeiling");
            m_PropPhysicsMaterial = serializedObject.FindProperty("m_PhysicsMaterial");
            m_PropDrawGizmos = serializedObject.FindProperty("m_DrawGizmos");
            m_PropDrawOnlySelected = serializedObject.FindProperty("m_DrawGizmosOnlyWhenSelected");
            m_PropGizmoAlpha = serializedObject.FindProperty("m_GizmoFillAlpha");
        }

        public override void OnInspectorGUI()
        {
            var builder = (GaussianSplatColliderBuilder)target;
            serializedObject.Update();

            GUILayout.Label("Collider Layers", EditorStyles.boldLabel);
            m_PropGroundLayer.intValue = EditorGUILayout.LayerField(
                new GUIContent("Ground Layer", "Layer for Floor collider (player ground checks)."),
                m_PropGroundLayer.intValue);
            m_PropWallLayer.intValue = EditorGUILayout.LayerField(
                new GUIContent("Wall Layer", "Layer for Wall and Ceiling colliders (blocks player + camera)."),
                m_PropWallLayer.intValue);
            m_PropObstacleLayer.intValue = EditorGUILayout.LayerField(
                new GUIContent("Obstacle Layer", "Layer for Obstacles (blocks movement while allowing camera passthrough)."),
                m_PropObstacleLayer.intValue);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Auto-Detect Project Layers"))
            {
                Undo.RecordObject(builder, "Auto-Detect Collider Layers");
                serializedObject.ApplyModifiedProperties();
                builder.AutoDetectProjectLayers();
                EditorUtility.SetDirty(builder);
                serializedObject.Update();
            }
            if (GUILayout.Button("Apply Layers to Baked Colliders"))
            {
                Undo.RegisterFullObjectHierarchyUndo(builder.gameObject, "Apply Collider Layers");
                serializedObject.ApplyModifiedProperties();
                builder.ApplyLayersToExistingColliders();
                EditorUtility.SetDirty(builder.gameObject);
                SceneView.RepaintAll();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space();
            GUILayout.Label("Build & Debug Settings", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(m_PropIncludeCeiling);
            EditorGUILayout.PropertyField(m_PropPhysicsMaterial);
            EditorGUILayout.PropertyField(m_PropDrawGizmos);
            if (m_PropDrawGizmos.boolValue)
            {
                EditorGUILayout.PropertyField(m_PropDrawOnlySelected);
                EditorGUILayout.PropertyField(m_PropGizmoAlpha);
            }

            EditorGUILayout.Space();
            m_ShowJsonFoldout = EditorGUILayout.Foldout(m_ShowJsonFoldout, "Optional JSON Import / Export (Not Needed Once Baked)", true);
            if (m_ShowJsonFoldout)
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.PropertyField(m_PropJsonAsset, new GUIContent("JSON TextAsset"));
                EditorGUILayout.PropertyField(m_PropJsonPath, new GUIContent("JSON Path"));
                EditorGUILayout.PropertyField(m_PropBuildOnStart, new GUIContent("Build On Start If Missing"));

                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Import JSON File..."))
                {
                    string file = EditorUtility.OpenFilePanel("Import Colliders JSON", Application.streamingAssetsPath, "json");
                    if (!string.IsNullOrEmpty(file) && File.Exists(file))
                    {
                        Undo.RegisterFullObjectHierarchyUndo(builder.gameObject, "Import Colliders JSON");
                        serializedObject.ApplyModifiedProperties();
                        if (builder.BuildFromJson(File.ReadAllText(file)))
                        {
                            EditorUtility.SetDirty(builder.gameObject);
                            SceneView.RepaintAll();
                        }
                    }
                }
                if (GUILayout.Button("Export Colliders JSON..."))
                {
                    string savePath = EditorUtility.SaveFilePanel("Export Colliders JSON", Application.streamingAssetsPath, $"{builder.gameObject.name}.colliders.json", "json");
                    if (!string.IsNullOrEmpty(savePath))
                    {
                        serializedObject.ApplyModifiedProperties();
                        File.WriteAllText(savePath, builder.ExportCurrentCollidersToJson());
                        AssetDatabase.Refresh();
                        Debug.Log($"[GaussianSplatColliderBuilder] Exported {builder.builtColliderCount} colliders to '{savePath}'");
                    }
                }
                EditorGUILayout.EndHorizontal();

                if (builder.HasJsonSource() && GUILayout.Button("Rebuild From Assigned JSON"))
                {
                    Undo.RegisterFullObjectHierarchyUndo(builder.gameObject, "Rebuild Gaussian Splat Colliders");
                    serializedObject.ApplyModifiedProperties();
                    if (builder.RebuildColliders())
                    {
                        EditorUtility.SetDirty(builder.gameObject);
                        SceneView.RepaintAll();
                    }
                }
                EditorGUI.indentLevel--;
            }

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space();
            if (GUILayout.Button("Clear All Baked Colliders"))
            {
                Undo.RegisterFullObjectHierarchyUndo(builder.gameObject, "Clear Gaussian Splat Colliders");
                builder.ClearColliders();
                EditorUtility.SetDirty(builder.gameObject);
                SceneView.RepaintAll();
            }

            if (!string.IsNullOrEmpty(builder.lastError))
            {
                EditorGUILayout.HelpBox(builder.lastError, MessageType.Warning);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Baked Colliders", builder.builtColliderCount.ToString());
            var manifest = builder.loadedManifest;
            if (manifest != null)
            {
                EditorGUILayout.LabelField("Floor / Ceiling Y", $"{manifest.floorY:F2} m / {manifest.ceilingY:F2} m");
                if (manifest.TryGetSuggestedSpawn(out Vector3 localSpawn))
                {
                    Vector3 worldSpawn = builder.transform.TransformPoint(localSpawn);
                    EditorGUILayout.LabelField("Suggested Spawn", $"({worldSpawn.x:F2}, {worldSpawn.y:F2}, {worldSpawn.z:F2})  [clearance {manifest.suggestedSpawnClearance:F2} m]");
                }
            }
        }
    }
}
