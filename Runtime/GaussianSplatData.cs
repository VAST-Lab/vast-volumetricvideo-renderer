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

        public void Downsample(int targetCount)
        {
            if (targetCount <= 0 || targetCount >= count) return;
            float stride = (float)count / targetCount;
            NativeArray<uint> newPos = Allocate(targetCount * 3);
            NativeArray<uint> newGeom = Allocate(targetCount * 3);
            NativeArray<uint> newCol = Allocate(targetCount);
            int shWordsPerSplat = shCoefficients == 0 ? 0 : (GaussianUtils.GetSHDataSize(shCoefficients) / 4);
            NativeArray<uint> newSh = Allocate(shCoefficients == 0 ? 1 : targetCount * shWordsPerSplat);
            if (shCoefficients == 0) newSh[0] = 0;

            for (int dst = 0; dst < targetCount; dst++)
            {
                int src = math.min((int)(dst * stride), count - 1);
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
