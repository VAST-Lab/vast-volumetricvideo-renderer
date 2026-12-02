// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace GaussianSplatting.Runtime
{
    [DisallowMultipleComponent]
    public class GaussianSplatArtworkBuilder : MonoBehaviour
    {
        public const string ContainerName = "GeneratedArtworks";

        [Serializable]
        public class BakedArtworkItem
        {
            [SerializeField] private string _id;
            [SerializeField] private string _name;
            [SerializeField] private Transform _targetTransform;
            [SerializeField] private Vector3 _sourceCenter;
            [SerializeField] private Vector3 _sourceRight;
            [SerializeField] private Vector3 _sourceUp;
            [SerializeField] private Vector3 _sourceNormal;
            [SerializeField] private float _width;
            [SerializeField] private float _height;
            [SerializeField] private float _depth;

            public string Id { get => _id; set => _id = value; }
            public string Name { get => _name; set => _name = value; }
            public Transform TargetTransform { get => _targetTransform; set => _targetTransform = value; }
            public Vector3 SourceCenter { get => _sourceCenter; set => _sourceCenter = value; }
            public Vector3 SourceRight { get => _sourceRight; set => _sourceRight = value; }
            public Vector3 SourceUp { get => _sourceUp; set => _sourceUp = value; }
            public Vector3 SourceNormal { get => _sourceNormal; set => _sourceNormal = value; }
            public float Width { get => _width; set => _width = value; }
            public float Height { get => _height; set => _height = value; }
            public float Depth { get => _depth; set => _depth = value; }
        }

        [Header("Metadata Source (Only Used During Bake / Rebuild)")]
        [SerializeField] private TextAsset _metadataJsonAsset;
        [SerializeField] private string _metadataJsonPath = "";

        [Header("Material & Asset Generation")]
        [SerializeField] private GaussianSplatArtworkMaterialMode _materialMode = GaussianSplatArtworkMaterialMode.UrpUnlit;
        [SerializeField] private bool _saveAssetsInProject = true;
        [SerializeField] private string _generatedAssetsFolder = "";

        [Header("Unity Alignment Transform")]
        [SerializeField] private Matrix4x4 _unityFromSource = Matrix4x4.identity;
        [SerializeField] private bool _hasUnityFromSource;

        [Header("Debug Visualization")]
        [SerializeField] private bool _drawGizmos = true;
        [SerializeField] private bool _drawGizmosOnlyWhenSelected;

        [SerializeField] private List<BakedArtworkItem> _bakedArtworks = new List<BakedArtworkItem>();

        [NonSerialized] private GaussianSplatArtworkManifest _loadedManifest;

        public TextAsset MetadataJsonAsset
        {
            get => _metadataJsonAsset;
            set => _metadataJsonAsset = value;
        }

        public string MetadataJsonPath
        {
            get => _metadataJsonPath;
            set => _metadataJsonPath = value;
        }

        public GaussianSplatArtworkMaterialMode MaterialMode
        {
            get => _materialMode;
            set => _materialMode = value;
        }

        public bool SaveAssetsInProject
        {
            get => _saveAssetsInProject;
            set => _saveAssetsInProject = value;
        }

        public string GeneratedAssetsFolder
        {
            get => _generatedAssetsFolder;
            set => _generatedAssetsFolder = value;
        }

        public Matrix4x4 UnityFromSource => _unityFromSource;
        public bool HasUnityFromSource => _hasUnityFromSource;
        public GaussianSplatArtworkManifest LoadedManifest => _loadedManifest;
        public IReadOnlyList<BakedArtworkItem> BakedArtworks => _bakedArtworks;
        public string LastError { get; private set; }

        public int BuiltArtworkCount
        {
            get
            {
                Transform container = transform.Find(ContainerName);
                return container != null ? container.childCount : 0;
            }
        }

        public bool HasMetadataSource() => _metadataJsonAsset != null || !string.IsNullOrWhiteSpace(_metadataJsonPath);

        public void SetUnityFromSource(Matrix4x4 unityFromSource)
        {
            _unityFromSource = unityFromSource;
            _hasUnityFromSource = true;
        }

        public void ClearArtworks()
        {
            Transform existing = transform.Find(ContainerName);
            if (existing != null)
            {
                if (Application.isPlaying)
                    Destroy(existing.gameObject);
                else
                    DestroyImmediate(existing.gameObject);
            }
            _bakedArtworks.Clear();
        }

        public bool RebuildFromAssignedMetadata()
        {
            LastError = null;
            string json = null;
            string baseDir = null;

            if (_metadataJsonAsset != null)
            {
                json = _metadataJsonAsset.text;
            }
            else if (!string.IsNullOrWhiteSpace(_metadataJsonPath))
            {
                string resolved = ResolvePath(_metadataJsonPath);
                if (!File.Exists(resolved))
                {
                    LastError = $"Hybrid metadata JSON not found: {resolved}";
                    return false;
                }
                json = File.ReadAllText(resolved);
                baseDir = Path.GetDirectoryName(resolved);
            }
            else
            {
                LastError = "No hybrid_metadata.json asset or path assigned.";
                return false;
            }

            GaussianSplatArtworkManifest parsed = GaussianSplatArtworkManifest.FromJson(json);
            if (parsed == null)
            {
                LastError = "Failed to parse hybrid_metadata.json.";
                return false;
            }

            Matrix4x4 xform = _hasUnityFromSource
                ? _unityFromSource
                : GaussianSplatArtworkManifest.GetDefaultMatrixForCoordinateSystem(parsed.GetSourceCoordinateSystem());

            return RebuildFromMetadata(
                json,
                xform,
                entry => LoadTextureFromDisk(baseDir, entry.TextureFront));
        }

        public bool RebuildFromMetadata(
            string metadataJson,
            Matrix4x4 unityFromSource,
            Func<GaussianSplatArtworkEntry, Texture2D> textureResolver = null,
            Func<GaussianSplatArtworkEntry, Mesh, Mesh> meshSaver = null,
            Func<GaussianSplatArtworkEntry, Material, bool, Material> materialSaver = null)
        {
            LastError = null;
            if (string.IsNullOrWhiteSpace(metadataJson))
            {
                LastError = "Hybrid metadata JSON is empty.";
                return false;
            }

            GaussianSplatArtworkManifest manifest = GaussianSplatArtworkManifest.FromJson(metadataJson);
            if (manifest == null)
            {
                LastError = "Failed to parse hybrid_metadata.json.";
                return false;
            }

            _loadedManifest = manifest;
            _unityFromSource = unityFromSource;
            _hasUnityFromSource = true;

            ClearArtworks();

            var containerGo = new GameObject(ContainerName);
            containerGo.transform.SetParent(transform, false);
            containerGo.transform.localPosition = Vector3.zero;
            containerGo.transform.localRotation = Quaternion.identity;
            containerGo.transform.localScale = Vector3.one;
            containerGo.isStatic = true;

            string fallbackDir = !string.IsNullOrWhiteSpace(_metadataJsonPath)
                ? Path.GetDirectoryName(ResolvePath(_metadataJsonPath))
                : null;

            GaussianSplatArtworkEntry[] entries = manifest.Artworks;
            int builtCount = 0;

            for (int i = 0; i < entries.Length; i++)
            {
                GaussianSplatArtworkEntry entry = entries[i];
                if (entry == null || !entry.Enabled)
                    continue;

                string safeName = SanitizeObjectName(string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name, i);
                var artGo = new GameObject(safeName);
                artGo.isStatic = true;
                artGo.transform.SetParent(containerGo.transform, false);

                Vector3 srcCenter = entry.GetCenter();
                Vector3 srcRight = entry.GetRight();
                Vector3 srcUp = entry.GetUp();
                Vector3 srcNormal = entry.GetNormal();

                ComputeUnityTransform(
                    srcCenter,
                    srcRight,
                    srcUp,
                    srcNormal,
                    unityFromSource,
                    out Vector3 localPos,
                    out Quaternion localRot);

                artGo.transform.localPosition = localPos;
                artGo.transform.localRotation = localRot;
                artGo.transform.localScale = Vector3.one;

                float width = Mathf.Max(0.01f, entry.Width);
                float height = Mathf.Max(0.01f, entry.Height);
                float depth = Mathf.Max(0.002f, entry.Depth);

                Mesh mesh = CreateArtworkBoxMesh($"{safeName}_Mesh", width, height, depth);
                if (meshSaver != null)
                    mesh = meshSaver(entry, mesh) ?? mesh;

                Texture2D frontTex = textureResolver != null
                    ? textureResolver(entry)
                    : LoadTextureFromDisk(fallbackDir, entry.TextureFront);

                Material frontMat = CreateArtworkMaterial(
                    $"{safeName}_Front",
                    _materialMode,
                    frontTex,
                    Color.white,
                    true);
                if (materialSaver != null)
                    frontMat = materialSaver(entry, frontMat, true) ?? frontMat;

                Material sideMat = CreateArtworkMaterial(
                    $"{safeName}_Side",
                    _materialMode,
                    null,
                    entry.GetSideColor(),
                    false);
                if (materialSaver != null)
                    sideMat = materialSaver(entry, sideMat, false) ?? sideMat;

                var mf = artGo.AddComponent<MeshFilter>();
                mf.sharedMesh = mesh;

                var mr = artGo.AddComponent<MeshRenderer>();
                mr.sharedMaterials = new[] { frontMat, sideMat };
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = _materialMode != GaussianSplatArtworkMaterialMode.UrpUnlit;

                _bakedArtworks.Add(new BakedArtworkItem
                {
                    Id = entry.Id,
                    Name = safeName,
                    TargetTransform = artGo.transform,
                    SourceCenter = srcCenter,
                    SourceRight = srcRight,
                    SourceUp = srcUp,
                    SourceNormal = srcNormal,
                    Width = width,
                    Height = height,
                    Depth = depth,
                });

                builtCount++;
            }

            Debug.Log($"[GaussianSplatArtworkBuilder] Built {builtCount} baked artwork meshes on '{name}'.", this);
            return true;
        }

        public int RealignArtworks(Matrix4x4 unityFromSource)
        {
            _unityFromSource = unityFromSource;
            _hasUnityFromSource = true;

            int updated = 0;
            for (int i = 0; i < _bakedArtworks.Count; i++)
            {
                BakedArtworkItem item = _bakedArtworks[i];
                if (item == null || item.TargetTransform == null)
                    continue;

                ComputeUnityTransform(
                    item.SourceCenter,
                    item.SourceRight,
                    item.SourceUp,
                    item.SourceNormal,
                    unityFromSource,
                    out Vector3 localPos,
                    out Quaternion localRot);

                item.TargetTransform.localPosition = localPos;
                item.TargetTransform.localRotation = localRot;
                item.TargetTransform.localScale = Vector3.one;
                updated++;
            }
            return updated;
        }

        public static void ComputeUnityTransform(
            Vector3 sourceCenter,
            Vector3 sourceRight,
            Vector3 sourceUp,
            Vector3 sourceNormal,
            Matrix4x4 unityFromSource,
            out Vector3 localPosition,
            out Quaternion localRotation)
        {
            localPosition = unityFromSource.MultiplyPoint3x4(sourceCenter);

            Vector3 upPrime = unityFromSource.MultiplyVector(sourceUp).normalized;
            Vector3 normalPrime = unityFromSource.MultiplyVector(sourceNormal).normalized;

            if (normalPrime.sqrMagnitude < 1e-6f)
                normalPrime = Vector3.back;
            if (upPrime.sqrMagnitude < 1e-6f)
                upPrime = Vector3.up;

            Vector3 forward = -normalPrime;
            Vector3 orthoUp = upPrime - Vector3.Dot(upPrime, forward) * forward;
            if (orthoUp.sqrMagnitude < 1e-6f)
                orthoUp = Mathf.Abs(Vector3.Dot(forward, Vector3.up)) < 0.95f ? Vector3.up : Vector3.right;
            orthoUp.Normalize();

            localRotation = Quaternion.LookRotation(forward, orthoUp);
        }

        public static Mesh CreateArtworkBoxMesh(string meshName, float width, float height, float depth)
        {
            float hx = Mathf.Max(0.005f, width * 0.5f);
            float hy = Mathf.Max(0.005f, height * 0.5f);
            float d = Mathf.Max(0.002f, depth);

            var vertices = new Vector3[24]
            {
                // Front face (z = 0, normal -Z)
                new Vector3(-hx, -hy, 0f),
                new Vector3(-hx, hy, 0f),
                new Vector3(hx, hy, 0f),
                new Vector3(hx, -hy, 0f),
                // Back face (z = +d, normal +Z)
                new Vector3(hx, -hy, d),
                new Vector3(hx, hy, d),
                new Vector3(-hx, hy, d),
                new Vector3(-hx, -hy, d),
                // Left face (x = -hx, normal -X)
                new Vector3(-hx, -hy, d),
                new Vector3(-hx, hy, d),
                new Vector3(-hx, hy, 0f),
                new Vector3(-hx, -hy, 0f),
                // Right face (x = +hx, normal +X)
                new Vector3(hx, -hy, 0f),
                new Vector3(hx, hy, 0f),
                new Vector3(hx, hy, d),
                new Vector3(hx, -hy, d),
                // Top face (y = +hy, normal +Y)
                new Vector3(-hx, hy, 0f),
                new Vector3(-hx, hy, d),
                new Vector3(hx, hy, d),
                new Vector3(hx, hy, 0f),
                // Bottom face (y = -hy, normal -Y)
                new Vector3(-hx, -hy, d),
                new Vector3(-hx, -hy, 0f),
                new Vector3(hx, -hy, 0f),
                new Vector3(hx, -hy, d),
            };

            var normals = new Vector3[24]
            {
                Vector3.back, Vector3.back, Vector3.back, Vector3.back,
                Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward,
                Vector3.left, Vector3.left, Vector3.left, Vector3.left,
                Vector3.right, Vector3.right, Vector3.right, Vector3.right,
                Vector3.up, Vector3.up, Vector3.up, Vector3.up,
                Vector3.down, Vector3.down, Vector3.down, Vector3.down,
            };

            var uvs = new Vector2[24];
            for (int f = 0; f < 6; f++)
            {
                int b = f * 4;
                uvs[b + 0] = new Vector2(0f, 0f);
                uvs[b + 1] = new Vector2(0f, 1f);
                uvs[b + 2] = new Vector2(1f, 1f);
                uvs[b + 3] = new Vector2(1f, 0f);
            }

            var frontTris = new[] { 0, 1, 2, 0, 2, 3 };
            var sideTris = new[]
            {
                4, 5, 6, 4, 6, 7,
                8, 9, 10, 8, 10, 11,
                12, 13, 14, 12, 14, 15,
                16, 17, 18, 16, 18, 19,
                20, 21, 22, 20, 22, 23,
            };

            var mesh = new Mesh
            {
                name = meshName,
                subMeshCount = 2,
            };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(frontTris, 0);
            mesh.SetTriangles(sideTris, 1);
            mesh.RecalculateBounds();
            mesh.RecalculateTangents();
            return mesh;
        }

        public static Material CreateArtworkMaterial(
            string materialName,
            GaussianSplatArtworkMaterialMode mode,
            Texture2D frontTexture,
            Color sideColor,
            bool isFrontFace)
        {
            Shader shader = ResolveArtworkShader(mode);
            var mat = new Material(shader)
            {
                name = materialName,
                renderQueue = (int)RenderQueue.Geometry,
            };

            mat.SetOverrideTag("RenderType", "Opaque");
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 0f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 1f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", (float)CullMode.Back);
            if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 0f);
            mat.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");

            Color baseColor = isFrontFace ? Color.white : sideColor;
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", baseColor);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", baseColor);

            if (isFrontFace && frontTexture != null)
            {
                if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", frontTexture);
                if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", frontTexture);
            }

            if (mode != GaussianSplatArtworkMaterialMode.UrpUnlit)
            {
                if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
                if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", isFrontFace ? 0.18f : 0.08f);

                if (mode == GaussianSplatArtworkMaterialMode.UrpLitEmissive && mat.HasProperty("_EmissionColor"))
                {
                    mat.EnableKeyword("_EMISSION");
                    if (isFrontFace && frontTexture != null)
                    {
                        if (mat.HasProperty("_EmissionMap")) mat.SetTexture("_EmissionMap", frontTexture);
                        mat.SetColor("_EmissionColor", Color.white * 0.85f);
                    }
                    else
                    {
                        mat.SetColor("_EmissionColor", baseColor * 0.35f);
                    }
                }
            }

            return mat;
        }

        private static Shader ResolveArtworkShader(GaussianSplatArtworkMaterialMode mode)
        {
            string[] candidates = mode == GaussianSplatArtworkMaterialMode.UrpUnlit
                ? new[]
                {
                    "Universal Render Pipeline/Unlit",
                    "Unlit/Texture",
                    "Unlit/Color",
                    "Universal Render Pipeline/Lit",
                    "Standard",
                }
                : new[]
                {
                    "Universal Render Pipeline/Lit",
                    "Universal Render Pipeline/Simple Lit",
                    "Universal Render Pipeline/Unlit",
                    "Standard",
                    "Unlit/Texture",
                };

            for (int i = 0; i < candidates.Length; i++)
            {
                Shader s = Shader.Find(candidates[i]);
                if (s != null)
                    return s;
            }
            return Shader.Find("Hidden/InternalErrorShader");
        }

        private static Texture2D LoadTextureFromDisk(string baseDir, string relativeOrAbsolutePath)
        {
            if (string.IsNullOrWhiteSpace(relativeOrAbsolutePath))
                return null;

            string full = Path.IsPathRooted(relativeOrAbsolutePath)
                ? relativeOrAbsolutePath
                : (!string.IsNullOrEmpty(baseDir) ? Path.Combine(baseDir, relativeOrAbsolutePath) : relativeOrAbsolutePath);

            if (!File.Exists(full))
                return null;

            byte[] bytes = File.ReadAllBytes(full);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, false);
            if (!ImageConversion.LoadImage(tex, bytes, false))
            {
                if (Application.isPlaying)
                    Destroy(tex);
                else
                    DestroyImmediate(tex);
                return null;
            }

            tex.name = Path.GetFileNameWithoutExtension(full);
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 8;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.Apply(true, true);
            return tex;
        }

        private static string ResolvePath(string rawPath)
        {
            string trimmed = rawPath.Trim();
            if (Path.IsPathRooted(trimmed))
                return Path.GetFullPath(trimmed);
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return Path.GetFullPath(Path.Combine(projectRoot, trimmed));
        }

        private static string SanitizeObjectName(string rawName, int index)
        {
            string candidate = string.IsNullOrWhiteSpace(rawName) ? $"Artwork_{index + 1:000}" : rawName.Trim();
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < invalid.Length; i++)
                candidate = candidate.Replace(invalid[i], '_');
            return candidate.Replace('/', '_').Replace('\\', '_');
        }

        private void OnDrawGizmos()
        {
            if (_drawGizmos && !_drawGizmosOnlyWhenSelected)
                DrawArtworkGizmos();
        }

        private void OnDrawGizmosSelected()
        {
            if (_drawGizmos && _drawGizmosOnlyWhenSelected)
                DrawArtworkGizmos();
        }

        private void DrawArtworkGizmos()
        {
            if (_bakedArtworks == null || _bakedArtworks.Count == 0)
                return;

            Matrix4x4 prevMatrix = Gizmos.matrix;
            for (int i = 0; i < _bakedArtworks.Count; i++)
            {
                BakedArtworkItem item = _bakedArtworks[i];
                if (item == null || item.TargetTransform == null)
                    continue;

                Gizmos.matrix = item.TargetTransform.localToWorldMatrix;
                Gizmos.color = new Color(0.15f, 0.85f, 1f, 0.9f);
                Gizmos.DrawWireCube(new Vector3(0f, 0f, item.Depth * 0.5f), new Vector3(item.Width, item.Height, item.Depth));
                Gizmos.color = new Color(1f, 0.85f, 0.2f, 0.95f);
                Gizmos.DrawLine(Vector3.zero, new Vector3(0f, 0f, -0.15f));
            }
            Gizmos.matrix = prevMatrix;
        }
    }
}
