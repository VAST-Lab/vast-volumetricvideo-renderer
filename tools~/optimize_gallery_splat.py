#!/usr/bin/env python3
# /// script
# requires-python = ">=3.10"
# dependencies = [
#   "numpy>=1.26",
#   "scipy>=1.12",
#   "zstandard>=0.22; python_version < '3.14'",
# ]
# ///
"""
optimize_gallery_splat.py

Deterministic, memory-mapped 3D Gaussian Splatting optimizer, coordinate-system converter,
and true Zstd-compressed SPZ v4 exporter for Unity (vast-volumetricvideo-renderer).

Features:
  - Fast np.memmap PLY ingestion (handles 5M+ splats / 1.2 GB in seconds)
  - Exact orthogonal coordinate conversion to Unity Left-Handed Y-Up
    (positions, covariance-preserving quaternions, and Wigner-D SH bands 1-3)
  - Robust RANSAC floor-plane detection, optional tilt leveling, and Y=0 alignment
  - Configurable floater cleanup modes: off (preserves all large/distant structural splats),
    gentle (extreme spikes only), or aggressive (voxel defloating + tighter bounds)
  - Opacity x area importance-based pruning for WebGPU (SH1) and Desktop (SH2/SH3) presets
  - 3D Morton (Z-order) spatial sorting for GPU cache locality & high Zstd compression
  - RFC 8878 Zstd-compressed SPZ v4 writer verified against Unity's SPZFileReader & ZstdDecoder
"""

from __future__ import annotations

import argparse
import json
import math
import os
import struct
import time
from dataclasses import dataclass
from typing import Optional

import numpy as np

# Cross-version Zstd support: Python 3.14+ stdlib compression.zstd -> zstandard package -> RFC 8878 raw fallback
try:
    import compression.zstd as _py_zstd

    def _zstd_compress(data: bytes, level: int = 9) -> bytes:
        return _py_zstd.compress(data, level=level)

    def _zstd_decompress(data: bytes) -> bytes:
        return _py_zstd.decompress(data)

    _ZSTD_BACKEND = "stdlib(compression.zstd)"
except ImportError:
    try:
        import zstandard as _zstandard

        def _zstd_compress(data: bytes, level: int = 9) -> bytes:
            return _zstandard.ZstdCompressor(level=level, write_content_size=True).compress(data)

        def _zstd_decompress(data: bytes) -> bytes:
            return _zstandard.ZstdDecompressor().decompress(data)

        _ZSTD_BACKEND = "zstandard"
    except ImportError:
        def _zstd_compress(data: bytes, level: int = 9) -> bytes:
            # Valid RFC 8878 Zstd frame using raw blocks (compatible with ZstdDecoder.cs)
            out = bytearray()
            out.extend(struct.pack("<I", 0xFD2FB528))
            out.append(0xA0)
            out.extend(struct.pack("<I", len(data)))
            max_block = 128 * 1024
            offset = 0
            while offset < len(data):
                block_size = min(len(data) - offset, max_block)
                is_last = (offset + block_size) >= len(data)
                hdr = (1 if is_last else 0) | (block_size << 3)
                out.append(hdr & 0xFF)
                out.append((hdr >> 8) & 0xFF)
                out.append((hdr >> 16) & 0xFF)
                out.extend(data[offset : offset + block_size])
                offset += block_size
            return bytes(out)

        def _zstd_decompress(data: bytes) -> bytes:
            # Minimal raw-block reader for self-verification fallback
            pos = 9
            out = bytearray()
            while pos < len(data):
                hdr = data[pos] | (data[pos + 1] << 8) | (data[pos + 2] << 16)
                pos += 3
                is_last = (hdr & 1) != 0
                bsize = hdr >> 3
                out.extend(data[pos : pos + bsize])
                pos += bsize
                if is_last:
                    break
            return bytes(out)

        _ZSTD_BACKEND = "raw-fallback"

# Exact SH constants matching Shaders/Resources/GaussianSplatting.hlsl
SH_C1 = 0.4886025
SH_C2 = np.array([1.0925484, -1.0925484, 0.3153916, -1.0925484, 0.5462742], dtype=np.float64)
SH_C3 = np.array(
    [-0.5900436, 2.8906114, -0.4570458, 0.3731763, -0.4570458, 1.4453057, -0.5900436],
    dtype=np.float64,
)

# Coordinate conversion presets (3x3 orthogonal matrices mapping source -> Unity LH Y-Up)
COORD_MATRICES: dict[str, np.ndarray] = {
    "raw": np.eye(3, dtype=np.float64),
    # Right-Handed Z-Up (Blender, LiDAR, Metashape, GalleryTest1-3):
    # Matches SuperSplat rot(90, 0, 180) [(-x, z, y)] + RH->LH Z-flip => (-x, z, -y), det = -1
    "rh_zup": np.array(
        [
            [-1.0, 0.0, 0.0],
            [0.0, 0.0, 1.0],
            [0.0, -1.0, 0.0],
        ],
        dtype=np.float64,
    ),
    # Standard COLMAP / OpenCV PLY (Right-Handed, Y-Down, Z-Forward) -> Unity LH Y-Up: (x, -y, z), det = -1
    "rh_ydown": np.array(
        [
            [1.0, 0.0, 0.0],
            [0.0, -1.0, 0.0],
            [0.0, 0.0, 1.0],
        ],
        dtype=np.float64,
    ),
    # Standard SPZ / OpenGL / SuperSplat (Right-Handed, Y-Up, Z-Back) -> Unity LH Y-Up: (x, y, -z), det = -1
    "rh_yup": np.array(
        [
            [1.0, 0.0, 0.0],
            [0.0, 1.0, 0.0],
            [0.0, 0.0, -1.0],
        ],
        dtype=np.float64,
    ),
}


@dataclass
class SplatCloud:
    pos: np.ndarray        # (N, 3) float32
    scale_log: np.ndarray  # (N, 3) float32 (log-scale as stored in PLY)
    quat_xyzw: np.ndarray  # (N, 4) float32 normalized XYZW
    f_dc: np.ndarray       # (N, 3) float32
    opacity_logit: np.ndarray  # (N,) float32
    sh_rest: Optional[np.ndarray]  # (N, K, 3) float32 where K in {0, 3, 8, 15}
    sh_degree: int


# ---------------------------------------------------------------------------
# PLY Reader (fast memory-mapped)
# ---------------------------------------------------------------------------

def read_ply_header(path: str) -> tuple[int, list[str], int]:
    props: list[str] = []
    count = -1
    binary_le = False
    in_vertex = False
    with open(path, "rb") as f:
        magic = f.readline().decode("ascii").strip()
        if magic != "ply":
            raise ValueError(f"Not a PLY file: {path}")
        while True:
            raw = f.readline()
            if not raw:
                raise EOFError("Incomplete PLY header")
            line = raw.decode("ascii").strip()
            if line == "end_header":
                data_offset = f.tell()
                break
            parts = line.split()
            if not parts or parts[0] in ("comment", "obj_info"):
                continue
            if parts[0] == "format":
                binary_le = line == "format binary_little_endian 1.0"
            elif parts[0] == "element":
                in_vertex = parts[1] == "vertex"
                if in_vertex:
                    count = int(parts[2])
            elif parts[0] == "property" and in_vertex:
                if parts[1] != "float":
                    raise ValueError(f"Expected float PLY properties, got {parts[1]} {parts[2]}")
                props.append(parts[2])
    if not binary_le or count <= 0:
        raise ValueError(f"Unsupported PLY format or empty vertex list in {path}")
    return count, props, data_offset


def load_ply(path: str) -> SplatCloud:
    t0 = time.perf_counter()
    count, props, offset = read_ply_header(path)
    idx = {name: i for i, name in enumerate(props)}

    rest_names = [f"f_rest_{i}" for i in range(45) if f"f_rest_{i}" in idx]
    n_rest = len(rest_names)
    degree_map = {0: 0, 9: 1, 24: 2, 45: 3}
    if n_rest not in degree_map:
        raise ValueError(f"Unexpected f_rest count: {n_rest}")
    sh_degree = degree_map[n_rest]
    k_coeffs = n_rest // 3

    mm = np.memmap(path, dtype="<f4", mode="r", offset=offset, shape=(count, len(props)))

    pos = np.empty((count, 3), dtype=np.float32)
    pos[:, 0] = mm[:, idx["x"]]
    pos[:, 1] = mm[:, idx["y"]]
    pos[:, 2] = mm[:, idx["z"]]

    scale_log = np.empty((count, 3), dtype=np.float32)
    scale_log[:, 0] = mm[:, idx["scale_0"]]
    scale_log[:, 1] = mm[:, idx["scale_1"]]
    scale_log[:, 2] = mm[:, idx["scale_2"]]

    # PLY stores rot_0 = W, rot_1..3 = X, Y, Z. Unity/SPZ uses XYZW.
    quat = np.empty((count, 4), dtype=np.float32)
    quat[:, 0] = mm[:, idx["rot_1"]]
    quat[:, 1] = mm[:, idx["rot_2"]]
    quat[:, 2] = mm[:, idx["rot_3"]]
    quat[:, 3] = mm[:, idx["rot_0"]]

    f_dc = np.empty((count, 3), dtype=np.float32)
    f_dc[:, 0] = mm[:, idx["f_dc_0"]]
    f_dc[:, 1] = mm[:, idx["f_dc_1"]]
    f_dc[:, 2] = mm[:, idx["f_dc_2"]]

    opacity_logit = np.array(mm[:, idx["opacity"]], dtype=np.float32, copy=True)

    sh_rest: Optional[np.ndarray] = None
    if k_coeffs > 0:
        # PLY f_rest is channel-major: R[0..K-1], G[0..K-1], B[0..K-1]
        rest_indices = [idx[f"f_rest_{i}"] for i in range(n_rest)]
        raw_rest = np.array(mm[:, rest_indices], dtype=np.float32, copy=True)
        # Reshape to (N, 3, K) then transpose to (N, K, 3)
        sh_rest = np.ascontiguousarray(raw_rest.reshape(count, 3, k_coeffs).transpose(0, 2, 1))

    del mm
    print(f"[load] {os.path.basename(path)}: {count:,} splats (SH{sh_degree}) in {time.perf_counter() - t0:.2f}s")
    return SplatCloud(
        pos=pos,
        scale_log=scale_log,
        quat_xyzw=quat,
        f_dc=f_dc,
        opacity_logit=opacity_logit,
        sh_rest=sh_rest,
        sh_degree=sh_degree,
    )


# ---------------------------------------------------------------------------
# Exact Quaternion & Real SH Orthogonal Transform Math
# ---------------------------------------------------------------------------

def _eval_sh_basis_band(dirs: np.ndarray, band: int) -> np.ndarray:
    """Evaluate exact ShadeSH basis polynomials from GaussianSplatting.hlsl for a given band (1, 2, or 3)."""
    # Note: ShadeSH negates dir (dir *= -1) before evaluating; both sides share the same convention
    d = -dirs
    x, y, z = d[:, 0], d[:, 1], d[:, 2]
    if band == 1:
        return SH_C1 * np.stack([-y, z, -x], axis=-1)
    if band == 2:
        xx, yy, zz = x * x, y * y, z * z
        xy, yz, xz = x * y, y * z, x * z
        return np.stack(
            [
                SH_C2[0] * xy,
                SH_C2[1] * yz,
                SH_C2[2] * (2.0 * zz - xx - yy),
                SH_C2[3] * xz,
                SH_C2[4] * (xx - yy),
            ],
            axis=-1,
        )
    if band == 3:
        xx, yy, zz = x * x, y * y, z * z
        return np.stack(
            [
                SH_C3[0] * y * (3.0 * xx - yy),
                SH_C3[1] * x * y * z,
                SH_C3[2] * y * (4.0 * zz - xx - yy),
                SH_C3[3] * z * (2.0 * zz - 3.0 * xx - 3.0 * yy),
                SH_C3[4] * x * (4.0 * zz - xx - yy),
                SH_C3[5] * z * (xx - yy),
                SH_C3[6] * x * (xx - 3.0 * yy),
            ],
            axis=-1,
        )
    raise ValueError(f"Unsupported SH band: {band}")


def compute_sh_transform_matrices(M: np.ndarray) -> dict[int, np.ndarray]:
    """
    Compute exact (2l+1)x(2l+1) coefficient transform matrices T_l for orthogonal 3x3 matrix M
    (works for both proper rotations det=+1 and reflections det=-1) such that:
        dot(Y_l(M @ d), T_l @ c_l) == dot(Y_l(d), c_l)
    for all unit directions d.
    """
    rng = np.random.default_rng(12345)
    # Use 64 random unit vectors for well-conditioned exact least-squares fit
    dirs = rng.normal(size=(64, 3))
    dirs /= np.linalg.norm(dirs, axis=1, keepdims=True)
    dirs_rot = dirs @ M.T  # d' = M d

    transforms: dict[int, np.ndarray] = {}
    for band in (1, 2, 3):
        Y_old = _eval_sh_basis_band(dirs, band)      # (64, 2l+1)
        Y_new = _eval_sh_basis_band(dirs_rot, band)  # (64, 2l+1)
        # Solve Y_new @ T = Y_old  =>  Y_new @ (T @ c) = Y_old @ c
        T, _, _, _ = np.linalg.lstsq(Y_new, Y_old, rcond=None)
        err = np.max(np.abs(Y_new @ T - Y_old))
        if err > 1e-5:
            raise RuntimeError(f"SH band {band} transform solve failed (max err={err:.2e})")
        # Zero out floating-point dust
        T[np.abs(T) < 1e-12] = 0.0
        transforms[band] = T.astype(np.float32)
    return transforms


def quats_xyzw_to_rotmats(q: np.ndarray) -> np.ndarray:
    """Vectorized unit quaternion (N, 4) XYZW -> rotation matrices (N, 3, 3)."""
    x, y, z, w = q[:, 0], q[:, 1], q[:, 2], q[:, 3]
    xx, yy, zz = x * x, y * y, z * z
    xy, xz, yz = x * y, x * z, y * z
    wx, wy, wz = w * x, w * y, w * z

    R = np.empty((q.shape[0], 3, 3), dtype=np.float32)
    R[:, 0, 0] = 1.0 - 2.0 * (yy + zz)
    R[:, 0, 1] = 2.0 * (xy - wz)
    R[:, 0, 2] = 2.0 * (xz + wy)
    R[:, 1, 0] = 2.0 * (xy + wz)
    R[:, 1, 1] = 1.0 - 2.0 * (xx + zz)
    R[:, 1, 2] = 2.0 * (yz - wx)
    R[:, 2, 0] = 2.0 * (xz - wy)
    R[:, 2, 1] = 2.0 * (yz + wx)
    R[:, 2, 2] = 1.0 - 2.0 * (xx + yy)
    return R


def rotmats_to_quats_xyzw(R: np.ndarray) -> np.ndarray:
    """Vectorized Shepperd's method: rotation matrices (N, 3, 3) -> unit quaternions (N, 4) XYZW."""
    N = R.shape[0]
    q = np.empty((N, 4), dtype=np.float32)

    m00, m11, m22 = R[:, 0, 0], R[:, 1, 1], R[:, 2, 2]
    trace = m00 + m11 + m22

    # 4 branches for numerical stability
    c0 = trace > 0.0
    c1 = (~c0) & (m00 >= m11) & (m00 >= m22)
    c2 = (~c0) & (~c1) & (m11 >= m22)
    c3 = (~c0) & (~c1) & (~c2)

    if np.any(c0):
        s = np.sqrt(np.maximum(1e-12, trace[c0] + 1.0)) * 2.0
        q[c0, 3] = 0.25 * s
        q[c0, 0] = (R[c0, 2, 1] - R[c0, 1, 2]) / s
        q[c0, 1] = (R[c0, 0, 2] - R[c0, 2, 0]) / s
        q[c0, 2] = (R[c0, 1, 0] - R[c0, 0, 1]) / s

    if np.any(c1):
        s = np.sqrt(np.maximum(1e-12, 1.0 + m00[c1] - m11[c1] - m22[c1])) * 2.0
        q[c1, 3] = (R[c1, 2, 1] - R[c1, 1, 2]) / s
        q[c1, 0] = 0.25 * s
        q[c1, 1] = (R[c1, 0, 1] + R[c1, 1, 0]) / s
        q[c1, 2] = (R[c1, 0, 2] + R[c1, 2, 0]) / s

    if np.any(c2):
        s = np.sqrt(np.maximum(1e-12, 1.0 + m11[c2] - m00[c2] - m22[c2])) * 2.0
        q[c2, 3] = (R[c2, 0, 2] - R[c2, 2, 0]) / s
        q[c2, 0] = (R[c2, 0, 1] + R[c2, 1, 0]) / s
        q[c2, 1] = 0.25 * s
        q[c2, 2] = (R[c2, 1, 2] + R[c2, 2, 1]) / s

    if np.any(c3):
        s = np.sqrt(np.maximum(1e-12, 1.0 + m22[c3] - m00[c3] - m11[c3])) * 2.0
        q[c3, 3] = (R[c3, 1, 0] - R[c3, 0, 1]) / s
        q[c3, 0] = (R[c3, 0, 2] + R[c3, 2, 0]) / s
        q[c3, 1] = (R[c3, 1, 2] + R[c3, 2, 1]) / s
        q[c3, 2] = 0.25 * s

    norms = np.linalg.norm(q, axis=1, keepdims=True)
    q /= np.maximum(norms, 1e-12)
    return q


def apply_orthogonal_transform(cloud: SplatCloud, M: np.ndarray, translation: np.ndarray) -> None:
    """In-place transform of positions, covariance-preserving quaternions, and SH bands 1-3."""
    M32 = M.astype(np.float32)
    t32 = translation.astype(np.float32)
    is_reflection = float(np.linalg.det(M)) < 0.0

    # 1. Positions: p' = M p + t
    cloud.pos = cloud.pos @ M32.T + t32

    # 2. Quaternions: normalize first, then R' = M @ R @ diag(-1 if reflection else 1, 1, 1)
    q_norms = np.linalg.norm(cloud.quat_xyzw, axis=1, keepdims=True)
    q_norm = cloud.quat_xyzw / np.maximum(q_norms, 1e-12)

    # Process in chunks to keep peak RAM modest for 5M splats
    N = cloud.pos.shape[0]
    chunk = 500_000
    out_q = np.empty_like(q_norm)
    for start in range(0, N, chunk):
        end = min(N, start + chunk)
        R = quats_xyzw_to_rotmats(q_norm[start:end])
        R_new = np.einsum("ij,njk->nik", M32, R)
        if is_reflection:
            R_new[:, :, 0] *= -1.0
        out_q[start:end] = rotmats_to_quats_xyzw(R_new)
    cloud.quat_xyzw = out_q

    # 3. Spherical Harmonics (bands 1..sh_degree)
    if cloud.sh_rest is not None and cloud.sh_degree > 0:
        T_mats = compute_sh_transform_matrices(M)
        band_slices = {1: (0, 3), 2: (3, 8), 3: (8, 15)}
        for band in range(1, cloud.sh_degree + 1):
            s0, s1 = band_slices[band]
            T = T_mats[band]  # (2l+1, 2l+1)
            for start in range(0, N, chunk):
                end = min(N, start + chunk)
                # (chunk, 2l+1, 3) -> contract over middle axis
                cloud.sh_rest[start:end, s0:s1, :] = np.einsum(
                    "ij,njc->nic", T, cloud.sh_rest[start:end, s0:s1, :]
                )


# ---------------------------------------------------------------------------
# Floor Detection & Leveling (in Unity Y-Up space)
# ---------------------------------------------------------------------------

def detect_and_level_floor(
    cloud: SplatCloud,
    level_tilt: bool = True,
    return_transform: bool = False,
) -> dict | tuple[dict, np.ndarray, np.ndarray]:
    """
    Detect the dominant flat floor plane in Unity Y-Up coordinates via histogram + RANSAC,
    optionally remove small floor tilt (< 5 deg), and shift Y so the floor sits cleanly at Y = 0.
    """
    N = cloud.pos.shape[0]
    step = max(1, N // 250_000)
    pts = cloud.pos[::step]
    op = 1.0 / (1.0 + np.exp(-np.clip(cloud.opacity_logit[::step], -20.0, 20.0)))

    # Focus on core interior region (5th..95th percentile in XZ) and higher-opacity splats
    op_thresh = max(0.08, float(np.percentile(op, 65)))
    good = np.isfinite(pts).all(axis=1) & (op >= op_thresh)
    if np.sum(good) < 1000:
        good = np.isfinite(pts).all(axis=1) & (op >= 0.05)

    p = pts[good]
    x_lo, x_hi = np.percentile(p[:, 0], [3, 97])
    z_lo, z_hi = np.percentile(p[:, 2], [3, 97])
    y_lo, y_hi = np.percentile(p[:, 1], [1, 99])
    core = p[
        (p[:, 0] >= x_lo) & (p[:, 0] <= x_hi)
        & (p[:, 2] >= z_lo) & (p[:, 2] <= z_hi)
        & (p[:, 1] >= y_lo) & (p[:, 1] <= y_hi)
    ]

    # Fine Y histogram (4 cm bins) to find lowest strong horizontal surface peak (the floor)
    bins = np.arange(y_lo - 0.1, y_hi + 0.1, 0.04)
    hist, edges = np.histogram(core[:, 1], bins=bins)
    centers = 0.5 * (edges[:-1] + edges[1:])
    # Smooth slightly over 3 bins
    smooth = np.convolve(hist.astype(np.float64), [0.25, 0.5, 0.25], mode="same")
    # Search bottom 40% of height range for strongest floor peak
    y_span = y_hi - y_lo
    lower_mask = centers <= (y_lo + 0.40 * y_span)
    lower_idx = np.where(lower_mask)[0]
    best_local = lower_idx[int(np.argmax(smooth[lower_idx]))]
    floor_y_rough = float(centers[best_local])

    # Gather candidate floor points within +-0.20m of rough floor height
    cand = core[np.abs(core[:, 1] - floor_y_rough) <= 0.20]
    if len(cand) < 100:
        cand = core[np.abs(core[:, 1] - floor_y_rough) <= 0.40]

    # RANSAC plane fit: y = a*x + b*z + c
    rng = np.random.default_rng(42)
    best_inliers = None
    best_count = -1
    inlier_thresh = 0.045  # 4.5 cm
    n_cand = len(cand)
    for _ in range(300):
        tri = cand[rng.choice(n_cand, size=3, replace=False)]
        v1 = tri[1] - tri[0]
        v2 = tri[2] - tri[0]
        nrm = np.cross(v1, v2)
        nrm_len = np.linalg.norm(nrm)
        if nrm_len < 1e-6:
            continue
        nrm /= nrm_len
        if abs(nrm[1]) < 0.98:  # must be nearly horizontal (< ~11 deg tilt)
            continue
        if nrm[1] < 0:
            nrm = -nrm
        dist = np.abs((cand - tri[0]) @ nrm)
        inliers = dist < inlier_thresh
        cnt = int(np.sum(inliers))
        if cnt > best_count:
            best_count = cnt
            best_inliers = inliers

    inlier_pts = cand[best_inliers] if best_inliers is not None and best_count >= 50 else cand
    # Least-squares plane y = a*x + b*z + c
    A = np.column_stack([inlier_pts[:, 0], inlier_pts[:, 2], np.ones(len(inlier_pts))])
    coef, _, _, _ = np.linalg.lstsq(A, inlier_pts[:, 1], rcond=None)
    a, b, c = float(coef[0]), float(coef[1]), float(coef[2])
    normal = np.array([-a, 1.0, -b], dtype=np.float64)
    normal /= np.linalg.norm(normal)
    tilt_deg = math.degrees(math.acos(np.clip(normal[1], -1.0, 1.0)))

    # Level tilt if requested and tilt is modest (< 8 deg)
    tilt_applied = 0.0
    R_level = np.eye(3, dtype=np.float64)
    t_floor = np.zeros(3, dtype=np.float64)
    if level_tilt and 0.02 < tilt_deg < 8.0:
        up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        axis = np.cross(normal, up)
        axis_len = np.linalg.norm(axis)
        if axis_len > 1e-8:
            axis /= axis_len
            angle = math.acos(np.clip(float(np.dot(normal, up)), -1.0, 1.0))
            # Rodrigues rotation matrix
            K = np.array(
                [
                    [0.0, -axis[2], axis[1]],
                    [axis[2], 0.0, -axis[0]],
                    [-axis[1], axis[0], 0.0],
                ],
                dtype=np.float64,
            )
            R_level = np.eye(3) + math.sin(angle) * K + (1.0 - math.cos(angle)) * (K @ K)
            # Rotate around floor centroid so XZ stays centered
            pivot = np.mean(inlier_pts, axis=0).astype(np.float64)
            # Compute leveled floor Y at pivot
            leveled_pivot = R_level @ pivot
            shift = np.array([0.0, -leveled_pivot[1], 0.0], dtype=np.float64)
            apply_orthogonal_transform(cloud, R_level, shift)
            t_floor = shift
            tilt_applied = tilt_deg
            floor_y_final = float(leveled_pivot[1])
        else:
            cloud.pos[:, 1] -= np.float32(c)
            t_floor = np.array([0.0, -float(np.float32(c)), 0.0], dtype=np.float64)
            floor_y_final = c
    else:
        floor_y_med = float(np.median(inlier_pts[:, 1]))
        cloud.pos[:, 1] -= np.float32(floor_y_med)
        t_floor = np.array([0.0, -float(np.float32(floor_y_med)), 0.0], dtype=np.float64)
        floor_y_final = floor_y_med

    print(
        f"[floor] rough_y={floor_y_rough:.3f}m, plane_y0={floor_y_final:.3f}m, "
        f"tilt={tilt_deg:.3f}deg (leveled={tilt_applied:.3f}deg), inliers={best_count:,}"
    )
    info = {
        "floor_y_before_shift": floor_y_final,
        "floor_tilt_deg": tilt_deg,
        "tilt_leveled_deg": tilt_applied,
        "floor_inliers": best_count,
    }
    if return_transform:
        return info, R_level, t_floor
    return info


def _rotation_y_matrix(yaw_deg: float) -> np.ndarray:
    """Unity Left-Handed rotation around +Y by yaw_deg (clockwise looking from +Y down to XZ)."""
    rad = math.radians(yaw_deg)
    c, s = math.cos(rad), math.sin(rad)
    # In Unity LH: RotY(theta) * (x, y, z) = (x*c + z*s, y, -x*s + z*c)
    return np.array(
        [
            [c, 0.0, s],
            [0.0, 1.0, 0.0],
            [-s, 0.0, c],
        ],
        dtype=np.float64,
    )


def detect_and_align_walls_xz(
    cloud: SplatCloud,
    manual_yaw_deg: float = 0.0,
    auto_align: bool = True,
    return_transform: bool = False,
) -> dict | tuple[dict, np.ndarray]:
    """
    Detect the dominant Manhattan wall orientation in the XZ plane (y in [0.3, 2.2]) and rotate
    the entire building around Y so major walls align cleanly with Unity's X and Z axes.
    Optionally applies an additional manual yaw offset in degrees.
    """
    auto_yaw_deg = 0.0
    if auto_align:
        N = cloud.pos.shape[0]
        step = max(1, N // 250_000)
        pts = cloud.pos[::step]
        op = 1.0 / (1.0 + np.exp(-np.clip(cloud.opacity_logit[::step], -20.0, 20.0)))
        smax = np.max(np.exp(np.clip(cloud.scale_log[::step], -12.0, 6.0)), axis=1)

        op_thresh = float(np.clip(np.percentile(op, 50), 0.05, 0.18))
        sel = (
            np.isfinite(pts).all(axis=1)
            & (pts[:, 1] >= 0.30)
            & (pts[:, 1] <= 2.20)
            & (op >= op_thresh)
            & (smax <= 0.75)
        )
        if np.sum(sel) >= 500:
            wpts = pts[sel]
            # Scale-boosted weights so flat white walls contribute strongly alongside textured walls
            wts = op[sel] * np.clip(smax[sel] / 0.035, 0.5, 6.0)
            x = wpts[:, 0].astype(np.float64)
            z = wpts[:, 2].astype(np.float64)
            # Restrict to core 1%..99% XZ so stray exterior floaters don't distort angle
            x_lo, x_hi = np.percentile(x, [1, 99])
            z_lo, z_hi = np.percentile(z, [1, 99])
            in_core = (x >= x_lo) & (x <= x_hi) & (z >= z_lo) & (z <= z_hi)
            x, z, wts = x[in_core], z[in_core], wts[in_core]

            def manhattan_score(deg: float, bin_w: float = 0.16) -> float:
                rad = math.radians(deg)
                c, s = math.cos(rad), math.sin(rad)
                # Project onto rotated X' and Z' axes simultaneously
                u = x * c + z * s
                v = -x * s + z * c
                score = 0.0
                for arr in (u, v):
                    amin = float(arr.min())
                    nbins = int((float(arr.max()) - amin) / bin_w) + 2
                    if nbins <= 1 or nbins > 5000:
                        continue
                    bidx = np.clip(((arr - amin) / bin_w).astype(np.int32), 0, nbins - 1)
                    hist = np.bincount(bidx, weights=wts, minlength=nbins)
                    # Sum of squared histogram peaks strongly rewards crisp axis-aligned walls
                    score += float(np.sum(hist * hist))
                return score

            # Coarse sweep [0, 90) at 0.5 deg -> fine sweep +-1.0 deg at 0.05 deg
            coarse_angles = np.arange(0.0, 90.0, 0.5)
            best_deg = max(coarse_angles, key=lambda d: manhattan_score(float(d), bin_w=0.18))
            fine_angles = np.arange(best_deg - 1.0, best_deg + 1.01, 0.05)
            best_deg = float(max(fine_angles, key=lambda d: manhattan_score(float(d), bin_w=0.12)))

            # Map into [-45, 45] so we take the smallest rotation to snap to X/Z axes
            if best_deg > 45.0:
                best_deg -= 90.0
            auto_yaw_deg = best_deg

    total_yaw_deg = auto_yaw_deg + float(manual_yaw_deg)
    R_y = np.eye(3, dtype=np.float64)
    if abs(total_yaw_deg) > 1e-3:
        R_y = _rotation_y_matrix(total_yaw_deg)
        apply_orthogonal_transform(cloud, R_y, np.zeros(3, dtype=np.float64))

    print(
        f"[align_xz] auto_yaw={auto_yaw_deg:+.2f}deg, manual_yaw={manual_yaw_deg:+.2f}deg -> total_yaw={total_yaw_deg:+.2f}deg"
    )
    info = {
        "auto_wall_yaw_deg": round(auto_yaw_deg, 3),
        "manual_yaw_deg": round(float(manual_yaw_deg), 3),
        "total_yaw_deg": round(total_yaw_deg, 3),
    }
    if return_transform:
        return info, R_y
    return info


def compute_unity_from_source(
    M_coord: np.ndarray,
    R_level: np.ndarray,
    t_floor: np.ndarray,
    R_y: np.ndarray,
) -> dict:
    """Compute exact composite affine transform p_unity = A @ p_source + b."""
    A = np.asarray(R_y, dtype=np.float64) @ np.asarray(R_level, dtype=np.float64) @ np.asarray(M_coord, dtype=np.float64)
    b = np.asarray(R_y, dtype=np.float64) @ np.asarray(t_floor, dtype=np.float64)
    M4 = np.eye(4, dtype=np.float64)
    M4[:3, :3] = A
    M4[:3, 3] = b
    return {
        "A_3x3": A.tolist(),
        "b_3": b.tolist(),
        "matrix_4x4": M4.tolist(),
        "matrix_4x4_flat_row_major": M4.ravel().tolist(),
        "det": float(np.linalg.det(A)),
    }


# ---------------------------------------------------------------------------
# Cleanup & Importance Pruning
# ---------------------------------------------------------------------------

def cleanup_and_prune(
    cloud: SplatCloud,
    target_splats: int,
    max_sh_degree: int,
    cleanup_mode: str = "off",
    min_opacity: float = 0.005,
    max_scale: float = 6.0,
    outlier_margin: float = 8.0,
) -> tuple[SplatCloud, dict]:
    """
    Deterministic cleanup and visual-importance pruning.

    cleanup_mode:
      - "off" (default for interiors): Removes only NaN/Inf, degenerate rotations, and invisible splats
        (opacity < min_opacity). Preserves all large/distant structural floor, wall, and window splats.
      - "gentle": Also drops extreme scale spikes (> max_scale, default 6m) and extreme far outliers
        (> outlier_margin outside 0.1%..99.9% core bounds), WITHOUT voxel density stripping.
      - "aggressive": Tighter scale/spatial bounds plus coarse voxel density floater filtering.
    """
    t0 = time.perf_counter()
    orig_count = cloud.pos.shape[0]

    # 1. Finite check (always required for valid GPU upload)
    valid = (
        np.isfinite(cloud.pos).all(axis=1)
        & np.isfinite(cloud.scale_log).all(axis=1)
        & np.isfinite(cloud.quat_xyzw).all(axis=1)
        & np.isfinite(cloud.f_dc).all(axis=1)
        & np.isfinite(cloud.opacity_logit)
        & (np.sum(cloud.quat_xyzw * cloud.quat_xyzw, axis=1) >= 1e-12)
    )

    opacity = 1.0 / (1.0 + np.exp(-np.clip(cloud.opacity_logit, -20.0, 20.0)))
    scale = np.exp(np.clip(cloud.scale_log, -12.0, 6.0))
    max_s = np.max(scale, axis=1)

    # Minimum opacity & non-degenerate scale check
    if min_opacity > 0.0:
        valid &= opacity >= min_opacity
    valid &= max_s >= 1e-5

    # 2. Optional floater cleanup
    if cleanup_mode in ("gentle", "aggressive"):
        eff_max_scale = max_scale if cleanup_mode == "gentle" else min(max_scale, 2.0)
        eff_margin = outlier_margin if cleanup_mode == "gentle" else min(outlier_margin, 2.5)
        pct_lo, pct_hi = (0.1, 99.9) if cleanup_mode == "gentle" else (0.5, 99.5)

        valid &= max_s <= eff_max_scale

        struct_mask = valid & (opacity >= max(0.05, float(np.percentile(opacity[valid], 50))))
        if np.sum(struct_mask) < 1000:
            struct_mask = valid
        core_pts = cloud.pos[struct_mask]
        lo = np.percentile(core_pts, pct_lo, axis=0)
        hi = np.percentile(core_pts, pct_hi, axis=0)
        min_bound = np.array([lo[0] - eff_margin, lo[1] - 1.5, lo[2] - eff_margin], dtype=np.float32)
        max_bound = np.array([hi[0] + eff_margin, hi[1] + 2.5, hi[2] + eff_margin], dtype=np.float32)
        valid &= (
            (cloud.pos[:, 0] >= min_bound[0]) & (cloud.pos[:, 0] <= max_bound[0])
            & (cloud.pos[:, 1] >= min_bound[1]) & (cloud.pos[:, 1] <= max_bound[1])
            & (cloud.pos[:, 2] >= min_bound[2]) & (cloud.pos[:, 2] <= max_bound[2])
        )
    else:
        min_bound = cloud.pos[valid].min(axis=0) if np.any(valid) else np.zeros(3, dtype=np.float32)

    kept_idx = np.flatnonzero(valid)
    after_clean = len(kept_idx)

    # 3. Optional voxel density defloater (aggressive mode only)
    if cleanup_mode == "aggressive" and after_clean > 1000:
        voxel_size = 0.45
        vcoords = np.floor((cloud.pos[kept_idx] - min_bound) / voxel_size).astype(np.int32)
        vkeys = (
            (vcoords[:, 0].astype(np.uint64) << 40)
            | (vcoords[:, 1].astype(np.uint64) << 20)
            | vcoords[:, 2].astype(np.uint64)
        )
        _, inv, counts = np.unique(vkeys, return_inverse=True, return_counts=True)
        min_voxel_density = max(3, int(after_clean / 500_000) * 2)
        kept_idx = kept_idx[counts[inv] >= min_voxel_density]
    after_voxel = len(kept_idx)

    # 4. Deterministic importance-based pruning to target_splats
    if target_splats > 0 and len(kept_idx) > target_splats:
        op_k = opacity[kept_idx]
        s_k = scale[kept_idx]
        s_sorted = np.sort(s_k, axis=1)
        # Generous scale cap (0.75m) so large smooth floor/wall/distant splats stay prioritized
        eff_area = np.minimum(s_sorted[:, 1], 0.75) * np.minimum(s_sorted[:, 2], 0.75)
        importance = op_k * np.sqrt(np.maximum(eff_area, 1e-8))
        # Deterministic top-k via stable sort on (-importance)
        order = np.argsort(-importance, kind="mergesort")[:target_splats]
        kept_idx = np.sort(kept_idx[order])

    # 5. Slice arrays & clamp SH degree
    out_deg = min(cloud.sh_degree, max(0, max_sh_degree))
    out_k = (out_deg + 1) * (out_deg + 1) - 1
    out_sh = None
    if out_k > 0 and cloud.sh_rest is not None:
        out_sh = np.ascontiguousarray(cloud.sh_rest[kept_idx, :out_k, :])

    pruned = SplatCloud(
        pos=np.ascontiguousarray(cloud.pos[kept_idx]),
        scale_log=np.ascontiguousarray(cloud.scale_log[kept_idx]),
        quat_xyzw=np.ascontiguousarray(cloud.quat_xyzw[kept_idx]),
        f_dc=np.ascontiguousarray(cloud.f_dc[kept_idx]),
        opacity_logit=np.ascontiguousarray(cloud.opacity_logit[kept_idx]),
        sh_rest=out_sh,
        sh_degree=out_deg,
    )

    stats = {
        "original_splats": orig_count,
        "cleanup_mode": cleanup_mode,
        "after_basic_cleanup": after_clean,
        "after_floater_filter": after_voxel,
        "final_splats": len(kept_idx),
        "final_sh_degree": out_deg,
        "elapsed_s": round(time.perf_counter() - t0, 2),
    }
    print(
        f"[prune:{cleanup_mode}] {orig_count:,} -> clean {after_clean:,} -> defloat {after_voxel:,} "
        f"-> final {len(kept_idx):,} (SH{out_deg}) in {stats['elapsed_s']:.2f}s"
    )
    return pruned, stats


# ---------------------------------------------------------------------------
# 3D Morton Spatial Sorting (boosts Zstd compression & GPU cache locality)
# ---------------------------------------------------------------------------

def _expand_bits_21(v: np.ndarray) -> np.ndarray:
    """Spread 21 bits of uint64 to every 3rd bit for 63-bit 3D Morton code."""
    x = v.astype(np.uint64) & 0x1FFFFF
    x = (x | (x << 32)) & 0x1F00000000FFFF
    x = (x | (x << 16)) & 0x1F0000FF0000FF
    x = (x | (x << 8)) & 0x100F00F00F00F00F
    x = (x | (x << 4)) & 0x10C30C30C30C30C3
    x = (x | (x << 2)) & 0x1249249249249249
    return x


def morton_sort(cloud: SplatCloud) -> None:
    t0 = time.perf_counter()
    pmin = cloud.pos.min(axis=0)
    pmax = cloud.pos.max(axis=0)
    span = np.maximum(pmax - pmin, 1e-6)
    norm = np.clip((cloud.pos - pmin) / span, 0.0, 1.0)
    q = (norm * ((1 << 21) - 1)).astype(np.uint64)
    codes = (_expand_bits_21(q[:, 0]) << 2) | (_expand_bits_21(q[:, 1]) << 1) | _expand_bits_21(q[:, 2])
    order = np.argsort(codes, kind="mergesort")

    cloud.pos = np.ascontiguousarray(cloud.pos[order])
    cloud.scale_log = np.ascontiguousarray(cloud.scale_log[order])
    cloud.quat_xyzw = np.ascontiguousarray(cloud.quat_xyzw[order])
    cloud.f_dc = np.ascontiguousarray(cloud.f_dc[order])
    cloud.opacity_logit = np.ascontiguousarray(cloud.opacity_logit[order])
    if cloud.sh_rest is not None:
        cloud.sh_rest = np.ascontiguousarray(cloud.sh_rest[order])
    print(f"[morton] sorted {len(order):,} splats in {time.perf_counter() - t0:.2f}s")


# ---------------------------------------------------------------------------
# True Zstd-Compressed SPZ v4 Encoder & Roundtrip Verifier
# ---------------------------------------------------------------------------

def encode_smallest3_quats(q_xyzw: np.ndarray) -> np.ndarray:
    """
    Vectorized exact match to GaussianUtils.EncodeSpzSmallest3Rotation(float4 xyzw).
    Returns uint32 array of length N.
    """
    q = q_xyzw.astype(np.float64)
    q /= np.maximum(np.linalg.norm(q, axis=1, keepdims=True), 1e-12)

    abs_q = np.abs(q)
    largest = np.argmax(abs_q, axis=1)  # (N,) in 0..3
    rows = np.arange(q.shape[0])

    # Ensure largest component is positive
    neg_largest = q[rows, largest] < 0.0
    q[neg_largest] = -q[neg_largest]

    # Gather the 3 non-largest components in ascending index order
    # Lookup table of the 3 remaining indices for each largest in 0..3
    lut = np.array(
        [
            [1, 2, 3],
            [0, 2, 3],
            [0, 1, 3],
            [0, 1, 2],
        ],
        dtype=np.int64,
    )
    other_idx = lut[largest]  # (N, 3)
    vals = np.take_along_axis(q, other_idx, axis=1)  # (N, 3)

    inv_sqrt2_inv = 511.0 / 0.7071067811865475
    mag = np.clip(np.floor(np.abs(vals) * inv_sqrt2_inv + 0.5), 0, 511).astype(np.uint32)
    sgn = np.where(vals < 0.0, np.uint32(512), np.uint32(0))
    comp = sgn | mag  # (N, 3)

    packed = (
        (largest.astype(np.uint32) << 30)
        | (comp[:, 0] << 20)
        | (comp[:, 1] << 10)
        | comp[:, 2]
    )
    return packed


def write_spz_v4(
    cloud: SplatCloud,
    out_path: str,
    fractional_bits: int = 12,
    zstd_level: int = 9,
) -> dict:
    """Write a truly Zstd-compressed SPZ v4 file compatible with Unity's SPZFileReader & ZstdDecoder."""
    t0 = time.perf_counter()
    N = cloud.pos.shape[0]
    degree = cloud.sh_degree
    k_coeffs = (degree + 1) * (degree + 1) - 1

    # Stream 0: Positions -> signed 24-bit fixed-point little-endian (N * 9 bytes)
    frac_scale = float(1 << fractional_bits)
    fixed = np.clip(np.round(cloud.pos.astype(np.float64) * frac_scale), -(1 << 23), (1 << 23) - 1).astype(np.int32)
    # Extract low 3 bytes per int32 (N, 3, 4) -> (N, 3, 3)
    pos_bytes = fixed.view(np.uint8).reshape(N, 3, 4)[:, :, :3].tobytes()

    # Stream 1: Alpha -> uint8 sigmoid(logit) * 255
    op = 1.0 / (1.0 + np.exp(-np.clip(cloud.opacity_logit.astype(np.float64), -20.0, 20.0)))
    alpha_bytes = np.clip(np.round(op * 255.0), 0, 255).astype(np.uint8).tobytes()

    # Stream 2: DC color -> uint8 (dc * 0.15 + 0.5) * 255
    col_u8 = np.clip(np.round((cloud.f_dc.astype(np.float64) * 0.15 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    col_bytes = col_u8.tobytes()

    # Stream 3: Scale -> uint8 (log_scale + 10) * 16
    scl_u8 = np.clip(np.round((cloud.scale_log.astype(np.float64) + 10.0) * 16.0), 0, 255).astype(np.uint8)
    scale_bytes = scl_u8.tobytes()

    # Stream 4: Rotation -> uint32 smallest-3 little-endian
    rot_u32 = encode_smallest3_quats(cloud.quat_xyzw)
    rot_bytes = rot_u32.astype("<u4").tobytes()

    raw_streams = [pos_bytes, alpha_bytes, col_bytes, scale_bytes, rot_bytes]
    stream_names = ["pos", "alpha", "color", "scale", "rot"]

    # Stream 5 (optional): SH -> uint8 (sh * 128 + 128), layout (N, K, 3)
    if degree > 0 and cloud.sh_rest is not None:
        sh_u8 = np.clip(np.round(cloud.sh_rest[:, :k_coeffs, :].astype(np.float64) * 128.0 + 128.0), 0, 255).astype(
            np.uint8
        )
        raw_streams.append(sh_u8.tobytes())
        stream_names.append("sh")

    # Compress each stream independently with RFC 8878 Zstd (no dictionary, content size included)
    comp_streams: list[bytes] = []
    for name, raw in zip(stream_names, raw_streams):
        comp = _zstd_compress(raw, level=zstd_level)
        comp_streams.append(comp)

    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    with open(out_path, "wb") as f:
        # 32-byte SPZ v4 header matching SPZFileReader.cs
        f.write(
            struct.pack(
                "<IIIBBBBIIII",
                0x5053474E,        # magic "NGSP"
                4,                 # version 4
                N,                 # splat count
                degree,            # SH degree
                fractional_bits,   # fractional bits
                0,                 # flags (0 = standard)
                len(raw_streams),  # stream count (5 or 6)
                32,                # tocOffset
                0, 0, 0,           # reserved
            )
        )
        # TOC: (compressedSize uint64, uncompressedSize uint64) per stream
        for comp, raw in zip(comp_streams, raw_streams):
            f.write(struct.pack("<QQ", len(comp), len(raw)))
        # Compressed stream payloads
        for comp in comp_streams:
            f.write(comp)

    total_raw = sum(len(r) for r in raw_streams)
    total_comp = os.path.getsize(out_path)
    elapsed = time.perf_counter() - t0
    print(
        f"[spz4] wrote {os.path.basename(out_path)}: {total_comp / (1024*1024):.2f} MiB "
        f"(raw streams {total_raw / (1024*1024):.2f} MiB, ratio {total_raw / max(1, total_comp):.2f}x) in {elapsed:.2f}s"
    )
    return {
        "path": out_path,
        "file_bytes": total_comp,
        "raw_stream_bytes": total_raw,
        "compression_ratio": round(total_raw / max(1, total_comp), 2),
        "stream_sizes_kb": {n: round(len(c) / 1024, 1) for n, c in zip(stream_names, comp_streams)},
    }


def verify_spz_v4(path: str) -> None:
    """Verify SPZ v4 file against SPZFileReader.cs and ZstdDecoder.cs invariants."""
    with open(path, "rb") as f:
        data = f.read()
    magic, ver, count, deg, frac, flags, stream_count, toc_offset, r0, r1, r2 = struct.unpack_from("<IIIBBBBIIII", data, 0)
    assert magic == 0x5053474E, f"Bad magic: {hex(magic)}"
    assert ver == 4, f"Bad version: {ver}"
    assert flags == 0, f"Unexpected flags: {flags}"
    assert (r0, r1, r2) == (0, 0, 0), "Nonzero reserved bytes"
    expected_streams = 5 if deg == 0 else 6
    assert stream_count == expected_streams, f"Expected {expected_streams} streams, got {stream_count}"
    assert toc_offset == 32

    toc_pos = toc_offset
    k = (deg + 1) * (deg + 1) - 1
    expected_bps = [9, 1, 3, 3, 4] + ([k * 3] if deg > 0 else [])
    toc = []
    for i in range(stream_count):
        c_size, u_size = struct.unpack_from("<QQ", data, toc_pos)
        toc_pos += 16
        assert u_size == count * expected_bps[i], f"Stream {i} size mismatch: {u_size} != {count * expected_bps[i]}"
        toc.append((c_size, u_size))

    payload_pos = toc_pos
    for i, (c_size, u_size) in enumerate(toc):
        chunk = data[payload_pos : payload_pos + c_size]
        payload_pos += c_size
        # Verify ZstdDecoder.cs frame header constraints
        z_magic = struct.unpack_from("<I", chunk, 0)[0]
        assert z_magic == 0xFD2FB528, f"Stream {i} bad zstd magic"
        z_flags = chunk[4]
        assert (z_flags & 8) == 0, f"Stream {i} reserved zstd flag set"
        assert (z_flags & 3) == 0, f"Stream {i} dictionary not supported by ZstdDecoder.cs"
        decomp = _zstd_decompress(chunk)
        assert len(decomp) == u_size, f"Stream {i} decompressed len mismatch"
    assert payload_pos == len(data), f"Trailing bytes: {len(data) - payload_pos}"


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------

def main() -> None:
    parser = argparse.ArgumentParser(description="Optimize 3DGS PLY to Unity-aligned Zstd SPZ v4")
    parser.add_argument("input_ply", help="Path to source .ply file")
    parser.add_argument("--out-dir", default=None, help="Output directory for preset .spz files")
    parser.add_argument("--out-file", default=None, help="Explicit single output .spz / .spz.bytes file path")
    parser.add_argument("--name", default=None, help="Base output name (defaults to input filename stem)")
    parser.add_argument(
        "--coord",
        choices=list(COORD_MATRICES.keys()),
        default="rh_zup",
        help="Source coordinate convention (default: rh_zup for GalleryTest PLYs)",
    )
    parser.add_argument("--no-floor-align", action="store_true", help="Skip automatic RANSAC floor Y=0 alignment")
    parser.add_argument("--no-level-tilt", action="store_true", help="Keep original floor tilt when aligning Y=0")
    parser.add_argument("--no-wall-align", action="store_true", help="Skip automatic Manhattan X/Z wall yaw alignment")
    parser.add_argument("--yaw-deg", type=float, default=0.0, help="Additional manual building Y-axis rotation in degrees (-180..180)")
    parser.add_argument(
        "--cleanup-mode",
        choices=["off", "gentle", "aggressive"],
        default="off",
        help="Floater cleanup aggressiveness (default: off to preserve large/far interior splats)",
    )
    parser.add_argument("--min-opacity", type=float, default=0.005, help="Drop splats below this opacity (0..1)")
    parser.add_argument("--max-scale", type=float, default=6.0, help="Max splat scale (m) in gentle/aggressive cleanup")
    parser.add_argument("--outlier-margin", type=float, default=8.0, help="Spatial outlier margin (m) in gentle/aggressive cleanup")
    parser.add_argument("--target-splats", type=int, default=400_000, help="Target splats when using --out-file (0 = keep all)")
    parser.add_argument("--sh-degree", type=int, default=1, help="SH degree when using --out-file (0..3)")
    parser.add_argument("--webgpu-splats", type=int, default=400_000, help="Target splats for WebGPU preset")
    parser.add_argument("--webgpu-sh", type=int, default=1, help="SH degree for WebGPU preset (default: 1)")
    parser.add_argument("--desktop-splats", type=int, default=1_750_000, help="Target splats for Desktop preset")
    parser.add_argument("--desktop-sh", type=int, default=2, help="SH degree for Desktop preset (default: 2)")
    parser.add_argument("--presets", nargs="+", choices=["webgpu", "desktop"], default=["webgpu", "desktop"])
    parser.add_argument("--zstd-level", type=int, default=9, help="Zstd compression level (1-19)")
    parser.add_argument("--save-aligned-npz", default=None, help="Optional path to save aligned cleaned positions+opacity .npz")
    parser.add_argument("--save-transform-json", default=None, help="Optional path to save unity_from_source transform JSON")
    args = parser.parse_args()

    if not args.out_file and not args.out_dir:
        parser.error("Provide either --out-file or --out-dir")

    print(f"[zstd] backend={_ZSTD_BACKEND}")
    stem = args.name or os.path.splitext(os.path.basename(args.input_ply))[0]
    cloud = load_ply(args.input_ply)

    M = COORD_MATRICES[args.coord]
    if not np.allclose(M, np.eye(3)):
        t0 = time.perf_counter()
        apply_orthogonal_transform(cloud, M, np.zeros(3, dtype=np.float64))
        print(f"[coord] applied '{args.coord}' -> Unity LH Y-Up in {time.perf_counter() - t0:.2f}s")

    floor_info = {}
    R_level = np.eye(3, dtype=np.float64)
    t_floor = np.zeros(3, dtype=np.float64)
    if not args.no_floor_align:
        floor_info, R_level, t_floor = detect_and_level_floor(
            cloud, level_tilt=not args.no_level_tilt, return_transform=True
        )

    yaw_info, R_y = detect_and_align_walls_xz(
        cloud,
        manual_yaw_deg=args.yaw_deg,
        auto_align=not args.no_wall_align,
        return_transform=True,
    )

    unity_from_source = compute_unity_from_source(M, R_level, t_floor, R_y)
    if args.save_transform_json:
        os.makedirs(os.path.dirname(os.path.abspath(args.save_transform_json)), exist_ok=True)
        with open(args.save_transform_json, "w", encoding="utf-8") as f:
            json.dump({"unity_from_source": unity_from_source}, f, indent=2)
        print(f"[transform] saved unity_from_source to {args.save_transform_json}")

    if args.save_aligned_npz:
        op = 1.0 / (1.0 + np.exp(-np.clip(cloud.opacity_logit, -20.0, 20.0)))
        scale_max = np.max(np.exp(np.clip(cloud.scale_log, -12.0, 6.0)), axis=1)
        np.savez(
            args.save_aligned_npz,
            pos=cloud.pos,
            opacity=op.astype(np.float32),
            scale_max=scale_max.astype(np.float32),
        )
        print(f"[cache] saved aligned point cache to {args.save_aligned_npz}")

    summary = {
        "source": args.input_ply,
        "coord": args.coord,
        "cleanup_mode": args.cleanup_mode,
        "floor": floor_info,
        "yaw": yaw_info,
        "unity_from_source": unity_from_source,
        "outputs": {},
    }

    if args.out_file:
        pruned, pstats = cleanup_and_prune(
            cloud,
            target_splats=args.target_splats,
            max_sh_degree=args.sh_degree,
            cleanup_mode=args.cleanup_mode,
            min_opacity=args.min_opacity,
            max_scale=args.max_scale,
            outlier_margin=args.outlier_margin,
        )
        morton_sort(pruned)
        wstats = write_spz_v4(pruned, args.out_file, zstd_level=args.zstd_level)
        verify_spz_v4(args.out_file)
        print(f"[verify] {os.path.basename(args.out_file)} PASSED SPZ v4 + ZstdDecoder checks")
        summary["outputs"]["single"] = {**pstats, **wstats}
    else:
        os.makedirs(args.out_dir, exist_ok=True)
        preset_configs = {
            "webgpu": (args.webgpu_splats, args.webgpu_sh),
            "desktop": (args.desktop_splats, args.desktop_sh),
        }
        for preset in args.presets:
            target_n, target_sh = preset_configs[preset]
            pruned, pstats = cleanup_and_prune(
                cloud,
                target_splats=target_n,
                max_sh_degree=target_sh,
                cleanup_mode=args.cleanup_mode,
                min_opacity=args.min_opacity,
                max_scale=args.max_scale,
                outlier_margin=args.outlier_margin,
            )
            morton_sort(pruned)
            out_path = os.path.join(args.out_dir, f"{stem}_{preset}.spz")
            wstats = write_spz_v4(pruned, out_path, zstd_level=args.zstd_level)
            verify_spz_v4(out_path)
            print(f"[verify] {os.path.basename(out_path)} PASSED SPZ v4 + ZstdDecoder checks")
            summary["outputs"][preset] = {**pstats, **wstats}

    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main()
