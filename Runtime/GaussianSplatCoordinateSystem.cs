// SPDX-License-Identifier: MIT
using Unity.Mathematics;

namespace GaussianSplatting.Runtime
{
    /// <summary>
    /// Source coordinate convention of a 3DGS .ply or .spz file when converting to Unity Left-Handed Y-Up.
    /// </summary>
    public enum GaussianSplatCoordinateSystem
    {
        /// <summary>No conversion. Use for files already baked in Unity Left-Handed Y-Up space (e.g. from optimize_gallery_splat.py).</summary>
        Raw = 0,
        /// <summary>Right-Handed Z-Up (Blender, LiDAR, Metashape, GalleryTest1-3.ply). Maps (x, y, z) -> (-x, z, -y).</summary>
        RightHandedZUp = 1,
        /// <summary>Right-Handed Y-Down, Z-Forward (standard COLMAP / OpenCV PLY). Maps (x, y, z) -> (x, -y, z).</summary>
        RightHandedYDown = 2,
        /// <summary>Right-Handed Y-Up, Z-Back (standard SPZ / OpenGL / SuperSplat). Maps (x, y, z) -> (x, y, -z).</summary>
        RightHandedYUp = 3,
    }

    public static unsafe class GaussianSplatCoordinateUtils
    {
        public static float3 TransformPosition(float3 p, GaussianSplatCoordinateSystem cs)
        {
            return cs switch
            {
                GaussianSplatCoordinateSystem.RightHandedZUp => new float3(-p.x, p.z, -p.y),
                GaussianSplatCoordinateSystem.RightHandedYDown => new float3(p.x, -p.y, p.z),
                GaussianSplatCoordinateSystem.RightHandedYUp => new float3(p.x, p.y, -p.z),
                _ => p
            };
        }

        /// <summary>
        /// Transforms a normalized XYZW splat quaternion under an orthogonal axis conversion M.
        /// When det(M) == -1 (handedness flip), flips column 0 of M*R so det(R') == +1 while preserving
        /// the exact 3D Gaussian ellipsoid covariance R' S^2 R'^T = M R S^2 R^T M^T.
        /// </summary>
        public static float4 TransformRotation(float4 qXYZW, GaussianSplatCoordinateSystem cs)
        {
            if (cs == GaussianSplatCoordinateSystem.Raw)
                return qXYZW;

            float3x3 R = new float3x3(new quaternion(math.normalize(qXYZW)));
            float3x3 M = GetAxisMatrix(cs);
            float3x3 A = math.mul(M, R);

            // All 3 non-raw presets flip handedness (det(M) == -1).
            // Flipping the first principal axis restores det(A) == +1 with identical covariance.
            A.c0 = -A.c0;

            quaternion qOut = new quaternion(A);
            return math.normalize(qOut.value);
        }

        public static float3x3 GetAxisMatrix(GaussianSplatCoordinateSystem cs)
        {
            return cs switch
            {
                // rows: (-1,0,0), (0,0,1), (0,-1,0)
                GaussianSplatCoordinateSystem.RightHandedZUp => new float3x3(
                    -1f, 0f, 0f,
                     0f, 0f, 1f,
                     0f, -1f, 0f),
                // rows: (1,0,0), (0,-1,0), (0,0,1)
                GaussianSplatCoordinateSystem.RightHandedYDown => new float3x3(
                     1f, 0f, 0f,
                     0f, -1f, 0f,
                     0f, 0f, 1f),
                // rows: (1,0,0), (0,1,0), (0,0,-1)
                GaussianSplatCoordinateSystem.RightHandedYUp => new float3x3(
                     1f, 0f, 0f,
                     0f, 1f, 0f,
                     0f, 0f, -1f),
                _ => float3x3.identity
            };
        }

        /// <summary>
        /// Transforms real Spherical Harmonics bands 1..3 in-place so ShadeSH(dir') == ShadeSH(dir).
        /// Exact matrices verified against Shaders/Resources/GaussianSplatting.hlsl.
        /// </summary>
        public static void TransformSH(float3* sh, int shCoefficients, GaussianSplatCoordinateSystem cs)
        {
            if (cs == GaussianSplatCoordinateSystem.Raw || shCoefficients <= 0)
                return;

            switch (cs)
            {
                case GaussianSplatCoordinateSystem.RightHandedYDown:
                    if (shCoefficients >= 3)
                    {
                        sh[0] = -sh[0];
                    }
                    if (shCoefficients >= 8)
                    {
                        sh[3] = -sh[3];
                        sh[4] = -sh[4];
                    }
                    if (shCoefficients >= 15)
                    {
                        sh[8] = -sh[8];
                        sh[9] = -sh[9];
                        sh[10] = -sh[10];
                    }
                    break;

                case GaussianSplatCoordinateSystem.RightHandedYUp:
                    if (shCoefficients >= 3)
                    {
                        sh[1] = -sh[1];
                    }
                    if (shCoefficients >= 8)
                    {
                        sh[4] = -sh[4];
                        sh[6] = -sh[6];
                    }
                    if (shCoefficients >= 15)
                    {
                        sh[9] = -sh[9];
                        sh[11] = -sh[11];
                        sh[13] = -sh[13];
                    }
                    break;

                case GaussianSplatCoordinateSystem.RightHandedZUp:
                    if (shCoefficients >= 3)
                    {
                        float3 c0 = sh[0], c1 = sh[1], c2 = sh[2];
                        sh[0] = -c1;
                        sh[1] = c0;
                        sh[2] = -c2;
                    }
                    if (shCoefficients >= 8)
                    {
                        const float kS3_2 = 0.8660254037844386f; // sqrt(3)/2
                        float3 c0 = sh[3], c1 = sh[4], c2 = sh[5], c3 = sh[6], c4 = sh[7];
                        sh[3] = c3;
                        sh[4] = -c1;
                        sh[5] = -0.5f * c2 - kS3_2 * c4;
                        sh[6] = -c0;
                        sh[7] = -kS3_2 * c2 + 0.5f * c4;
                    }
                    if (shCoefficients >= 15)
                    {
                        const float kS5_8 = 0.7905694150420949f;  // sqrt(5/8)
                        const float kS3_8 = 0.6123724356957945f;  // sqrt(3/8)
                        const float kS15_4 = 0.9682458365518543f; // sqrt(15)/4
                        float3 c0 = sh[8], c1 = sh[9], c2 = sh[10], c3 = sh[11], c4 = sh[12], c5 = sh[13], c6 = sh[14];
                        sh[8] = kS5_8 * c3 - kS3_8 * c5;
                        sh[9] = c1;
                        sh[10] = kS3_8 * c3 + kS5_8 * c5;
                        sh[11] = -kS5_8 * c0 - kS3_8 * c2;
                        sh[12] = 0.25f * c4 + kS15_4 * c6;
                        sh[13] = kS3_8 * c0 - kS5_8 * c2;
                        sh[14] = kS15_4 * c4 - 0.25f * c6;
                    }
                    break;
            }
        }
    }
}
