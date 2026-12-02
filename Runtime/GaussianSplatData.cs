// SPDX-License-Identifier: MIT
using System;
using System.IO;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace GaussianSplatting.Runtime
{
    // CPU side buffers for uploading the splat data to the GPU.
    // Disposed after the upload, or pooled for 4DGS frame rings.
    public sealed class GaussianSplatData : IDisposable
    {
        public int count { get; internal set; }
        public int shDegree { get; internal set; }
        public int shCoefficients { get; internal set; }
        public NativeArray<uint> positions, geometry, colors, sh;
        public Bounds bounds;
        public bool isPooled;

        public GaussianSplatData(int count, int degree)
        {
            if (count <= 0 || count > 16_000_000)
                throw new InvalidDataException("Splat count must be between 1 and 16,000,000");
            if (degree < 0 || degree > 3)
                throw new InvalidDataException("Only SH degrees 0 through 3 are supported");
            this.count = count;
            shDegree = degree;
            shCoefficients = (degree + 1) * (degree + 1) - 1;
            try
            {
                positions = Allocate(count * 3); // float3
                geometry = Allocate(count * 3); // quat, half2 scaleXY, half2 scaleZ/opacity
                colors = Allocate(count); // biased RGB10E2
                sh = Allocate(shCoefficients == 0 ? 1 : count * (GaussianUtils.GetSHDataSize(shCoefficients) / 4));
                if (shCoefficients == 0) sh[0] = 0;
            }
            catch { Dispose(); throw; }
        }

        static NativeArray<uint> Allocate(int length) => new(length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

        /// <summary>
        /// Importance-based downsampling: scores each splat by opacity * sqrt(clamped projected area)
        /// instead of naive uniform striding, keeping the most visually impactful splats and preserving bounds.
        /// </summary>
        public void Downsample(int targetCount)
        {
            if (targetCount <= 0 || targetCount >= count) return;

            var scored = new (float score, int idx)[count];
            for (int i = 0; i < count; ++i)
            {
                uint g1 = geometry[i * 3 + 1];
                uint g2 = geometry[i * 3 + 2];
                float sx = math.f16tof32(g1 & 0xFFFFu);
                float sy = math.f16tof32(g1 >> 16);
                float sz = math.f16tof32(g2 & 0xFFFFu);
                float op = math.f16tof32(g2 >> 16);

                // Two largest axes (clamped at 0.25m so hazy background blobs don't outrank crisp detail)
                float sMin = math.min(sx, math.min(sy, sz));
                float sMax = math.max(sx, math.max(sy, sz));
                float sMid = (sx + sy + sz) - sMin - sMax;
                float area = math.min(sMax, 0.25f) * math.min(sMid, 0.25f);
                float score = op * math.sqrt(math.max(area, 1e-8f));
                scored[i] = (score, i);
            }

            // Sort descending by importance, then restore spatial order on kept indices
            Array.Sort(scored, (a, b) => b.score.CompareTo(a.score));
            var keptIndices = new int[targetCount];
            for (int i = 0; i < targetCount; ++i)
                keptIndices[i] = scored[i].idx;
            Array.Sort(keptIndices);

            NativeArray<uint> newPos = Allocate(targetCount * 3);
            NativeArray<uint> newGeom = Allocate(targetCount * 3);
            NativeArray<uint> newCol = Allocate(targetCount);
            int shWordsPerSplat = shCoefficients == 0 ? 0 : (GaussianUtils.GetSHDataSize(shCoefficients) / 4);
            NativeArray<uint> newSh = Allocate(shCoefficients == 0 ? 1 : targetCount * shWordsPerSplat);
            if (shCoefficients == 0) newSh[0] = 0;

            for (int dst = 0; dst < targetCount; dst++)
            {
                int src = keptIndices[dst];
                newPos[dst * 3 + 0] = positions[src * 3 + 0];
                newPos[dst * 3 + 1] = positions[src * 3 + 1];
                newPos[dst * 3 + 2] = positions[src * 3 + 2];
                newGeom[dst * 3 + 0] = geometry[src * 3 + 0];
                newGeom[dst * 3 + 1] = geometry[src * 3 + 1];
                newGeom[dst * 3 + 2] = geometry[src * 3 + 2];
                newCol[dst] = colors[src];
                for (int w = 0; w < shWordsPerSplat; w++)
                {
                    newSh[dst * shWordsPerSplat + w] = sh[src * shWordsPerSplat + w];
                }
            }

            positions.Dispose();
            geometry.Dispose();
            colors.Dispose();
            sh.Dispose();

            positions = newPos;
            geometry = newGeom;
            colors = newCol;
            sh = newSh;
            count = targetCount;
        }

        /// <summary>
        /// Detects the dominant lower horizontal floor peak (for indoor scans) and shifts all Y positions
        /// so the floor rests cleanly at local Y = 0.
        /// </summary>
        public float AlignFloorToZero()
        {
            if (count <= 0 || !positions.IsCreated) return 0f;

            // Sample up to 65,536 splats to find the lowest strong horizontal surface peak
            int step = math.max(1, count / 65536);
            var ySamples = new System.Collections.Generic.List<float>(math.min(count, 65536));
            for (int i = 0; i < count; i += step)
            {
                float op = math.f16tof32(geometry[i * 3 + 2] >> 16);
                if (op < 0.08f) continue;
                float y = math.asfloat(positions[i * 3 + 1]);
                if (math.isfinite(y)) ySamples.Add(y);
            }
            if (ySamples.Count < 32) return 0f;

            ySamples.Sort();
            float yLo = ySamples[(int)(ySamples.Count * 0.01f)];
            float yHi = ySamples[(int)(ySamples.Count * 0.99f)];
            float span = math.max(0.1f, yHi - yLo);

            // Build 5 cm histogram across the bottom 40% of the height range
            float binSize = 0.05f;
            float searchMax = yLo + span * 0.40f;
            int numBins = math.max(1, (int)math.ceil((searchMax - yLo) / binSize));
            var hist = new int[numBins];
            for (int i = 0; i < ySamples.Count; ++i)
            {
                float y = ySamples[i];
                if (y < yLo || y >= searchMax) continue;
                int b = math.clamp((int)((y - yLo) / binSize), 0, numBins - 1);
                hist[b]++;
            }

            int bestBin = 0;
            int bestCount = -1;
            for (int b = 0; b < numBins; ++b)
            {
                int smoothed = hist[b] + (b > 0 ? hist[b - 1] / 2 : 0) + (b + 1 < numBins ? hist[b + 1] / 2 : 0);
                if (smoothed > bestCount)
                {
                    bestCount = smoothed;
                    bestBin = b;
                }
            }

            float floorY = yLo + (bestBin + 0.5f) * binSize;
            for (int i = 0; i < count; ++i)
            {
                float y = math.asfloat(positions[i * 3 + 1]) - floorY;
                positions[i * 3 + 1] = math.asuint(y);
            }
            bounds.center -= new Vector3(0f, floorY, 0f);
            return floorY;
        }

        public void Dispose()
        {
            if (isPooled) return;
            if (positions.IsCreated) positions.Dispose();
            if (geometry.IsCreated) geometry.Dispose();
            if (colors.IsCreated) colors.Dispose();
            if (sh.IsCreated) sh.Dispose();
        }

        public void ForceDispose()
        {
            isPooled = false;
            Dispose();
        }
    }
}
