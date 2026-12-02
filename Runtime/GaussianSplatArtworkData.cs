// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace GaussianSplatting.Runtime
{
    public enum GaussianSplatArtworkMaterialMode
    {
        UrpUnlit = 0,
        UrpLit = 1,
        UrpLitEmissive = 2,
    }

    [Serializable]
    public class GaussianSplatArtworkEntry
    {
        [SerializeField] private string _id;
        [SerializeField] private string _name;
        [SerializeField] private bool _enabled = true;
        [SerializeField] private string _label;
        [SerializeField] private float[] _center;
        [SerializeField] private float[] _right;
        [SerializeField] private float[] _up;
        [SerializeField] private float[] _normal;
        [SerializeField] private float _width = 1f;
        [SerializeField] private float _height = 1f;
        [SerializeField] private float _depth = 0.025f;
        [SerializeField] private float[] _sideColorRgb;
        [SerializeField] private string _textureFront;
        [SerializeField] private int[] _textureResolution;
        [SerializeField] private string _glbPath;
        [SerializeField] private int _splatsRemoved;
        [SerializeField] private float _alignmentRmseM;

        public string Id { get => _id; set => _id = value; }
        public string Name { get => _name; set => _name = value; }
        public bool Enabled { get => _enabled; set => _enabled = value; }
        public string Label { get => _label; set => _label = value; }
        public float Width { get => _width; set => _width = value; }
        public float Height { get => _height; set => _height = value; }
        public float Depth { get => _depth; set => _depth = value; }
        public string TextureFront { get => _textureFront; set => _textureFront = value; }
        public string GlbPath { get => _glbPath; set => _glbPath = value; }
        public int SplatsRemoved { get => _splatsRemoved; set => _splatsRemoved = value; }
        public float AlignmentRmseM { get => _alignmentRmseM; set => _alignmentRmseM = value; }

        public Vector3 GetCenter() => ToVector3(_center, Vector3.zero);
        public Vector3 GetRight() => ToVector3(_right, Vector3.right);
        public Vector3 GetUp() => ToVector3(_up, Vector3.up);
        public Vector3 GetNormal() => ToVector3(_normal, Vector3.forward);

        public Color GetSideColor()
        {
            if (_sideColorRgb != null && _sideColorRgb.Length >= 3)
            {
                return new Color(
                    Mathf.Clamp01(_sideColorRgb[0]),
                    Mathf.Clamp01(_sideColorRgb[1]),
                    Mathf.Clamp01(_sideColorRgb[2]),
                    1f);
            }
            return new Color(0.12f, 0.12f, 0.12f, 1f);
        }

        public Vector2Int GetTextureResolution()
        {
            if (_textureResolution != null && _textureResolution.Length >= 2)
                return new Vector2Int(_textureResolution[0], _textureResolution[1]);
            return Vector2Int.zero;
        }

        public void SetBasis(Vector3 center, Vector3 right, Vector3 up, Vector3 normal)
        {
            _center = new[] { center.x, center.y, center.z };
            _right = new[] { right.x, right.y, right.z };
            _up = new[] { up.x, up.y, up.z };
            _normal = new[] { normal.x, normal.y, normal.z };
        }

        public void SetSideColorRgb(float r, float g, float b)
        {
            _sideColorRgb = new[] { r, g, b };
        }

        public void SetTextureResolution(int widthPx, int heightPx)
        {
            _textureResolution = new[] { widthPx, heightPx };
        }

        private static Vector3 ToVector3(float[] arr, Vector3 fallback)
        {
            if (arr != null && arr.Length >= 3)
                return new Vector3(arr[0], arr[1], arr[2]);
            return fallback;
        }
    }

    [Serializable]
    public class GaussianSplatArtworkManifest
    {
        public const string ExpectedSchema = "vast_hybrid_artworks";

        [SerializeField] private string _schema = ExpectedSchema;
        [SerializeField] private int _version = 1;
        [SerializeField] private string _sourceCoordinateSystem = "rh_zup";
        [SerializeField] private string _prunedPly;
        [SerializeField] private int _splatsBefore;
        [SerializeField] private int _splatsAfter;
        [SerializeField] private int _splatsRemoved;
        [SerializeField] private float _splatsReductionPct;
        [SerializeField] private float _estimatedVramSavedMb;
        [SerializeField] private string _packedGlb;
        [SerializeField] private GaussianSplatArtworkEntry[] _artworks = Array.Empty<GaussianSplatArtworkEntry>();

        public string Schema => _schema;
        public int Version => _version;
        public string SourceCoordinateSystem => _sourceCoordinateSystem;
        public string PrunedPly => _prunedPly;
        public int SplatsBefore => _splatsBefore;
        public int SplatsAfter => _splatsAfter;
        public int SplatsRemoved => _splatsRemoved;
        public float SplatsReductionPct => _splatsReductionPct;
        public float EstimatedVramSavedMb => _estimatedVramSavedMb;
        public string PackedGlb => _packedGlb;
        public GaussianSplatArtworkEntry[] Artworks => _artworks ?? Array.Empty<GaussianSplatArtworkEntry>();

        public GaussianSplatCoordinateSystem GetSourceCoordinateSystem()
        {
            if (string.IsNullOrWhiteSpace(_sourceCoordinateSystem))
                return GaussianSplatCoordinateSystem.RightHandedZUp;

            string norm = _sourceCoordinateSystem.Trim().ToLowerInvariant();
            return norm switch
            {
                "rh_zup" => GaussianSplatCoordinateSystem.RightHandedZUp,
                "righthandedzup" => GaussianSplatCoordinateSystem.RightHandedZUp,
                "rh_ydown" => GaussianSplatCoordinateSystem.RightHandedYDown,
                "righthandedydown" => GaussianSplatCoordinateSystem.RightHandedYDown,
                "rh_yup" => GaussianSplatCoordinateSystem.RightHandedYUp,
                "righthandedyup" => GaussianSplatCoordinateSystem.RightHandedYUp,
                "raw" => GaussianSplatCoordinateSystem.Raw,
                "unity_lh_yup" => GaussianSplatCoordinateSystem.Raw,
                _ => GaussianSplatCoordinateSystem.RightHandedZUp,
            };
        }

        public static Matrix4x4 GetDefaultMatrixForCoordinateSystem(GaussianSplatCoordinateSystem cs)
        {
            Matrix4x4 m = Matrix4x4.identity;
            switch (cs)
            {
                case GaussianSplatCoordinateSystem.RightHandedZUp:
                    m.SetRow(0, new Vector4(-1f, 0f, 0f, 0f));
                    m.SetRow(1, new Vector4(0f, 0f, 1f, 0f));
                    m.SetRow(2, new Vector4(0f, -1f, 0f, 0f));
                    break;
                case GaussianSplatCoordinateSystem.RightHandedYDown:
                    m.SetRow(0, new Vector4(1f, 0f, 0f, 0f));
                    m.SetRow(1, new Vector4(0f, -1f, 0f, 0f));
                    m.SetRow(2, new Vector4(0f, 0f, 1f, 0f));
                    break;
                case GaussianSplatCoordinateSystem.RightHandedYUp:
                    m.SetRow(0, new Vector4(1f, 0f, 0f, 0f));
                    m.SetRow(1, new Vector4(0f, 1f, 0f, 0f));
                    m.SetRow(2, new Vector4(0f, 0f, -1f, 0f));
                    break;
            }
            return m;
        }

        public static GaussianSplatArtworkManifest FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            object parsed = ArtworkJsonReader.Parse(json);
            if (parsed is not Dictionary<string, object> root)
                return null;

            var manifest = new GaussianSplatArtworkManifest
            {
                _schema = GetString(root, "schema", ExpectedSchema),
                _version = GetInt(root, "version", 1),
                _sourceCoordinateSystem = GetString(root, "source_coordinate_system", "rh_zup"),
                _prunedPly = GetString(root, "pruned_ply", ""),
                _splatsBefore = GetInt(root, "splats_before", 0),
                _splatsAfter = GetInt(root, "splats_after", 0),
                _splatsRemoved = GetInt(root, "splats_removed", 0),
                _splatsReductionPct = GetFloat(root, "splats_reduction_pct", 0f),
                _estimatedVramSavedMb = GetFloat(root, "estimated_vram_saved_mb", 0f),
                _packedGlb = GetString(root, "packed_glb", ""),
            };

            if (root.TryGetValue("artworks", out object artsObj) && artsObj is List<object> artList)
            {
                var entries = new List<GaussianSplatArtworkEntry>(artList.Count);
                for (int i = 0; i < artList.Count; i++)
                {
                    if (artList[i] is not Dictionary<string, object> item)
                        continue;

                    var entry = new GaussianSplatArtworkEntry
                    {
                        Id = GetString(item, "id", $"artwork_{i + 1:000}"),
                        Name = GetString(item, "name", $"Artwork_{i + 1:000}"),
                        Enabled = GetBool(item, "enabled", true),
                        Label = GetString(item, "label", "artwork"),
                        Width = GetFloat(item, "width", 1f),
                        Height = GetFloat(item, "height", 1f),
                        Depth = GetFloat(item, "depth", 0.025f),
                        TextureFront = GetString(item, "texture_front", ""),
                        GlbPath = GetString(item, "glb_path", ""),
                        SplatsRemoved = GetInt(item, "splats_removed", 0),
                        AlignmentRmseM = GetFloat(item, "alignment_rmse_m", 0f),
                    };

                    Vector3 c = GetVector3(item, "center", Vector3.zero);
                    Vector3 r = GetVector3(item, "right", Vector3.right);
                    Vector3 u = GetVector3(item, "up", Vector3.up);
                    Vector3 n = GetVector3(item, "normal", Vector3.forward);
                    entry.SetBasis(c, r, u, n);

                    if (TryGetFloatArray(item, "side_color_rgb", out float[] sideRgb) && sideRgb.Length >= 3)
                        entry.SetSideColorRgb(sideRgb[0], sideRgb[1], sideRgb[2]);

                    if (TryGetIntArray(item, "texture_resolution", out int[] texRes) && texRes.Length >= 2)
                        entry.SetTextureResolution(texRes[0], texRes[1]);

                    entries.Add(entry);
                }
                manifest._artworks = entries.ToArray();
            }

            return manifest;
        }

        public static bool TryParseUnityFromSourceJson(string json, out Matrix4x4 matrix)
        {
            matrix = Matrix4x4.identity;
            if (string.IsNullOrWhiteSpace(json))
                return false;

            object parsed = ArtworkJsonReader.Parse(json);
            if (parsed is not Dictionary<string, object> root)
                return false;

            Dictionary<string, object> payload = root;
            if (root.TryGetValue("unity_from_source", out object nested) && nested is Dictionary<string, object> nestedDict)
                payload = nestedDict;

            if (TryGetFloatArray(payload, "matrix_4x4_flat_row_major", out float[] flat) && flat.Length == 16)
            {
                for (int r = 0; r < 4; r++)
                {
                    for (int c = 0; c < 4; c++)
                        matrix[r, c] = flat[r * 4 + c];
                }
                return true;
            }

            if (payload.TryGetValue("matrix_4x4", out object m4Obj) && m4Obj is List<object> rows && rows.Count == 4)
            {
                for (int r = 0; r < 4; r++)
                {
                    if (rows[r] is not List<object> cols || cols.Count != 4)
                        return false;
                    for (int c = 0; c < 4; c++)
                        matrix[r, c] = Convert.ToSingle(cols[c], CultureInfo.InvariantCulture);
                }
                return true;
            }

            if (payload.TryGetValue("A_3x3", out object aObj) && aObj is List<object> aRows && aRows.Count == 3)
            {
                for (int r = 0; r < 3; r++)
                {
                    if (aRows[r] is not List<object> aCols || aCols.Count != 3)
                        return false;
                    for (int c = 0; c < 3; c++)
                        matrix[r, c] = Convert.ToSingle(aCols[c], CultureInfo.InvariantCulture);
                }
                if (TryGetFloatArray(payload, "b_3", out float[] b) && b.Length == 3)
                {
                    matrix[0, 3] = b[0];
                    matrix[1, 3] = b[1];
                    matrix[2, 3] = b[2];
                }
                matrix[3, 3] = 1f;
                return true;
            }

            return false;
        }

        private static string GetString(Dictionary<string, object> dict, string key, string fallback)
        {
            if (dict.TryGetValue(key, out object val) && val != null)
                return Convert.ToString(val, CultureInfo.InvariantCulture) ?? fallback;
            return fallback;
        }

        private static int GetInt(Dictionary<string, object> dict, string key, int fallback)
        {
            if (!dict.TryGetValue(key, out object val) || val == null)
                return fallback;
            if (val is double d)
                return (int)Math.Round(d);
            return int.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : fallback;
        }

        private static float GetFloat(Dictionary<string, object> dict, string key, float fallback)
        {
            if (!dict.TryGetValue(key, out object val) || val == null)
                return fallback;
            if (val is double d)
                return (float)d;
            return float.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                ? parsed
                : fallback;
        }

        private static bool GetBool(Dictionary<string, object> dict, string key, bool fallback)
        {
            if (!dict.TryGetValue(key, out object val) || val == null)
                return fallback;
            if (val is bool b)
                return b;
            return bool.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), out bool parsed)
                ? parsed
                : fallback;
        }

        private static Vector3 GetVector3(Dictionary<string, object> dict, string key, Vector3 fallback)
        {
            if (TryGetFloatArray(dict, key, out float[] arr) && arr.Length >= 3)
                return new Vector3(arr[0], arr[1], arr[2]);
            return fallback;
        }

        private static bool TryGetFloatArray(Dictionary<string, object> dict, string key, out float[] result)
        {
            result = null;
            if (!dict.TryGetValue(key, out object val) || val is not List<object> list)
                return false;
            result = new float[list.Count];
            for (int i = 0; i < list.Count; i++)
                result[i] = list[i] != null ? Convert.ToSingle(list[i], CultureInfo.InvariantCulture) : 0f;
            return true;
        }

        private static bool TryGetIntArray(Dictionary<string, object> dict, string key, out int[] result)
        {
            result = null;
            if (!dict.TryGetValue(key, out object val) || val is not List<object> list)
                return false;
            result = new int[list.Count];
            for (int i = 0; i < list.Count; i++)
                result[i] = list[i] != null ? Convert.ToInt32(list[i], CultureInfo.InvariantCulture) : 0;
            return true;
        }

        private sealed class ArtworkJsonReader
        {
            private readonly string _json;
            private int _pos;

            private ArtworkJsonReader(string json)
            {
                _json = json;
                _pos = 0;
            }

            public static object Parse(string json)
            {
                if (string.IsNullOrWhiteSpace(json))
                    return null;
                var reader = new ArtworkJsonReader(json);
                return reader.ReadValue();
            }

            private void SkipWhitespace()
            {
                while (_pos < _json.Length && char.IsWhiteSpace(_json[_pos]))
                    _pos++;
            }

            private object ReadValue()
            {
                SkipWhitespace();
                if (_pos >= _json.Length)
                    return null;

                char c = _json[_pos];
                return c switch
                {
                    '{' => ReadObject(),
                    '[' => ReadArray(),
                    '"' => ReadString(),
                    't' => ReadLiteral("true", true),
                    'f' => ReadLiteral("false", false),
                    'n' => ReadLiteral("null", null),
                    _ => ReadNumber(),
                };
            }

            private Dictionary<string, object> ReadObject()
            {
                var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                _pos++;
                SkipWhitespace();
                if (_pos < _json.Length && _json[_pos] == '}')
                {
                    _pos++;
                    return dict;
                }

                while (_pos < _json.Length)
                {
                    SkipWhitespace();
                    if (_pos >= _json.Length || _json[_pos] != '"')
                        break;
                    string key = ReadString();
                    SkipWhitespace();
                    if (_pos < _json.Length && _json[_pos] == ':')
                        _pos++;
                    dict[key] = ReadValue();
                    SkipWhitespace();
                    if (_pos < _json.Length && _json[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    if (_pos < _json.Length && _json[_pos] == '}')
                        _pos++;
                    break;
                }
                return dict;
            }

            private List<object> ReadArray()
            {
                var list = new List<object>();
                _pos++;
                SkipWhitespace();
                if (_pos < _json.Length && _json[_pos] == ']')
                {
                    _pos++;
                    return list;
                }

                while (_pos < _json.Length)
                {
                    list.Add(ReadValue());
                    SkipWhitespace();
                    if (_pos < _json.Length && _json[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    if (_pos < _json.Length && _json[_pos] == ']')
                        _pos++;
                    break;
                }
                return list;
            }

            private string ReadString()
            {
                var sb = new StringBuilder();
                _pos++;
                while (_pos < _json.Length)
                {
                    char c = _json[_pos++];
                    if (c == '"')
                        return sb.ToString();
                    if (c == '\\' && _pos < _json.Length)
                    {
                        char esc = _json[_pos++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_pos + 4 <= _json.Length &&
                                    ushort.TryParse(_json.Substring(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code))
                                {
                                    sb.Append((char)code);
                                    _pos += 4;
                                }
                                break;
                            default:
                                sb.Append(esc);
                                break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }

            private object ReadLiteral(string token, object value)
            {
                if (_pos + token.Length <= _json.Length && string.Compare(_json, _pos, token, 0, token.Length, StringComparison.Ordinal) == 0)
                {
                    _pos += token.Length;
                    return value;
                }
                _pos++;
                return null;
            }

            private object ReadNumber()
            {
                int start = _pos;
                while (_pos < _json.Length)
                {
                    char c = _json[_pos];
                    if (char.IsDigit(c) || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                        _pos++;
                    else
                        break;
                }
                string slice = _json.Substring(start, _pos - start);
                if (double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                    return number;
                return 0.0;
            }
        }
    }
}
