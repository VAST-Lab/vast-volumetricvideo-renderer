#!/usr/bin/env python3
# /// script
# requires-python = ">=3.10"
# dependencies = [
#   "numpy>=1.26",
#   "scipy>=1.12",
#   "pillow>=10.0",
#   "zstandard>=0.22; python_version < '3.14'",
# ]
# ///
"""
extract_interior_colliders.py

Automatic interior collision detector & primitive fitter for 3D Gaussian Splatting.
Designed for indoor architectural / gallery spaces:
  - Flat floor -> single BoxCollider (top surface at Y = 0)
  - Flat ceiling (robust to ceiling noise) -> optional BoxCollider
  - Vertical walls (full or partial height, axis-aligned or angled) -> minimal floor-to-ceiling BoxColliders
  - Isolated pillars / columns / pedestals -> CapsuleCollider, BoxCollider, or SphereCollider
  - Automatically computes a safe interior player spawn point on open floor
  - Exports Unity-ready .colliders.json and an optional top-down + elevation debug PNG

Accepts Unity-aligned .spz / .spz.bytes (v4), .npz cache, or raw .ply files.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import struct
import time
from dataclasses import dataclass, field
from typing import Optional

import numpy as np
from scipy import ndimage

try:
    import compression.zstd as _py_zstd

    def _zstd_decompress(data: bytes) -> bytes:
        return _py_zstd.decompress(data)
except ImportError:
    try:
        import zstandard as _zstandard

        def _zstd_decompress(data: bytes) -> bytes:
            return _zstandard.ZstdDecompressor().decompress(data)
    except ImportError:
        def _zstd_decompress(data: bytes) -> bytes:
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


# ---------------------------------------------------------------------------
# Input Loading (.spz v4, .npz, or .ply)
# ---------------------------------------------------------------------------

def load_points_from_spz_v4(path: str) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Read Unity-aligned positions, opacities, and max scales from an SPZ v4 file."""
    with open(path, "rb") as f:
        data = f.read()
    magic, ver, count, deg, frac, flags, stream_count, toc_offset = struct.unpack_from("<IIIBBBBI", data, 0)
    if magic != 0x5053474E or ver != 4:
        raise ValueError(f"Expected SPZ v4 file: {path} (got magic={hex(magic)}, ver={ver})")

    toc_pos = toc_offset
    toc = []
    for _ in range(stream_count):
        c_size, u_size = struct.unpack_from("<QQ", data, toc_pos)
        toc_pos += 16
        toc.append((c_size, u_size))

    payload_pos = toc_pos
    streams = []
    for i in range(4):  # pos, alpha, color, scale
        c_size, u_size = toc[i]
        streams.append(_zstd_decompress(data[payload_pos : payload_pos + c_size]))
        payload_pos += c_size

    # Decode fixed-24 positions (count, 3)
    raw_pos = np.frombuffer(streams[0], dtype=np.uint8).reshape(count, 3, 3)
    # Sign-extend 24-bit signed little-endian into int32
    padded = np.zeros((count, 3, 4), dtype=np.uint8)
    padded[:, :, 1:4] = raw_pos
    fixed = padded.view("<i4").reshape(count, 3) >> 8
    pos = (fixed.astype(np.float32)) / float(1 << frac)

    # Decode alpha
    opacity = np.frombuffer(streams[1], dtype=np.uint8).astype(np.float32) / 255.0

    # Decode scale
    scl_u8 = np.frombuffer(streams[3], dtype=np.uint8).reshape(count, 3).astype(np.float32)
    scale_max = np.exp(np.max(scl_u8, axis=1) / 16.0 - 10.0).astype(np.float32)
    return pos, opacity, scale_max


def load_points_from_npz(path: str) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    d = np.load(path)
    return d["pos"].astype(np.float32), d["opacity"].astype(np.float32), d["scale_max"].astype(np.float32)


def load_points(path: str, coord: str = "rh_zup") -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    lower = path.lower()
    if lower.endswith(".spz") or lower.endswith(".spz.bytes"):
        return load_points_from_spz_v4(path)
    if lower.endswith(".npz"):
        return load_points_from_npz(path)
    if lower.endswith(".ply"):
        # Lazy import from sibling optimizer module
        import sys
        sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
        import optimize_gallery_splat as opt

        cloud = opt.load_ply(path)
        M = opt.COORD_MATRICES[coord]
        if not np.allclose(M, np.eye(3)):
            opt.apply_orthogonal_transform(cloud, M, np.zeros(3, dtype=np.float64))
        opt.detect_and_level_floor(cloud, level_tilt=True)
        op = 1.0 / (1.0 + np.exp(-np.clip(cloud.opacity_logit, -20.0, 20.0)))
        smax = np.max(np.exp(np.clip(cloud.scale_log, -12.0, 6.0)), axis=1)
        return cloud.pos, op.astype(np.float32), smax.astype(np.float32)
    raise ValueError(f"Unsupported input extension: {ext}")


# ---------------------------------------------------------------------------
# Collider Primitives
# ---------------------------------------------------------------------------

@dataclass
class PrimitiveCollider:
    name: str
    type: str        # "box", "capsule", "sphere"
    category: str    # "floor", "ceiling", "wall", "obstacle"
    center: list[float]
    rotationEuler: list[float] = field(default_factory=lambda: [0.0, 0.0, 0.0])
    size: list[float] = field(default_factory=lambda: [1.0, 1.0, 1.0])
    radius: float = 0.5
    height: float = 2.0

    def to_dict(self) -> dict:
        return {
            "name": self.name,
            "type": self.type,
            "category": self.category,
            "center": [round(float(v), 4) for v in self.center],
            "rotationEuler": [round(float(v), 3) for v in self.rotationEuler],
            "size": [round(float(v), 4) for v in self.size],
            "radius": round(float(self.radius), 4),
            "height": round(float(self.height), 4),
        }


# ---------------------------------------------------------------------------
# Ceiling Height Detection (robust to noisy ceilings)
# ---------------------------------------------------------------------------

def detect_ceiling_height(pos: np.ndarray, opacity: np.ndarray, scale_max: np.ndarray) -> float:
    op_thresh = max(0.08, float(np.percentile(opacity, 70)))
    good = (
        np.isfinite(pos).all(axis=1)
        & (opacity >= op_thresh)
        & (scale_max <= 0.5)
        & (pos[:, 1] >= 1.8)
        & (pos[:, 1] <= 7.0)
    )
    if np.sum(good) < 200:
        return 3.5

    ys = pos[good, 1]
    bins = np.arange(1.8, 7.0, 0.08)
    hist, edges = np.histogram(ys, bins=bins)
    centers = 0.5 * (edges[:-1] + edges[1:])
    smooth = np.convolve(hist.astype(np.float64), [0.25, 0.5, 0.25], mode="same")

    # Find strong peaks above 2.3m (avoid partial partition tops if a clear higher ceiling exists)
    upper = centers >= 2.3
    if not np.any(upper):
        return 3.5
    u_smooth = smooth[upper]
    u_centers = centers[upper]
    peak_max = float(np.max(u_smooth))
    if peak_max <= 0:
        return 3.5

    # Local maxima above 35% of max upper peak; pick the highest significant ceiling plane
    local_peaks = []
    for i in range(1, len(u_smooth) - 1):
        if u_smooth[i] >= u_smooth[i - 1] and u_smooth[i] >= u_smooth[i + 1] and u_smooth[i] >= 0.35 * peak_max:
            local_peaks.append((float(u_centers[i]), float(u_smooth[i])))
    if local_peaks:
        # Prefer the highest substantial peak (true ceiling over lower lighting rails / partial walls)
        ceiling_y = max(local_peaks, key=lambda kv: kv[0])[0]
    else:
        ceiling_y = float(u_centers[int(np.argmax(u_smooth))])

    return float(np.clip(ceiling_y, 2.4, 6.0))


# ---------------------------------------------------------------------------
# Wall Line-Segment Fitting via Iterative Oriented Projection
# ---------------------------------------------------------------------------

def _dominant_angle(pts_xz: np.ndarray, weights: np.ndarray) -> float:
    """Find the wall direction angle theta in [0, pi) that concentrates points onto narrowest/strongest lines."""
    # Coarse 1-degree Radon/Hough peak search over perpendicular projection p = -x*sin(t) + z*cos(t)
    thetas = np.deg2rad(np.arange(0.0, 180.0, 1.0))
    sin_t = np.sin(thetas)
    cos_t = np.cos(thetas)
    x = pts_xz[:, 0]
    z = pts_xz[:, 1]

    best_score = -1.0
    best_theta = 0.0
    best_rho = 0.0
    bin_w = 0.14  # 14 cm line-band quantization

    for i in range(len(thetas)):
        # Perpendicular coordinate
        perp = -x * sin_t[i] + z * cos_t[i]
        pmin = float(perp.min())
        nbins = int((float(perp.max()) - pmin) / bin_w) + 2
        if nbins <= 1:
            continue
        bidx = np.clip(((perp - pmin) / bin_w).astype(np.int32), 0, nbins - 1)
        hist = np.bincount(bidx, weights=weights, minlength=nbins)
        # 2-bin sliding sum captures walls straddling a bin edge (~28cm band)
        if nbins >= 2:
            pair = hist[:-1] + hist[1:]
            bi = int(np.argmax(pair))
            score = float(pair[bi])
            rho = pmin + (bi + 1.0) * bin_w
        else:
            bi = int(np.argmax(hist))
            score = float(hist[bi])
            rho = pmin + (bi + 0.5) * bin_w
        if score > best_score:
            best_score = score
            best_theta = float(thetas[i])
            best_rho = rho

    return best_theta, best_rho


def extract_wall_segments_from_mask(
    mask: np.ndarray,
    density: np.ndarray,
    x_min: float,
    z_min: float,
    cell: float,
    ceiling_h: float,
    max_walls: int = 28,
    min_wall_len: float = 0.70,
    max_gap: float = 0.70,
    band_half_width: float = 0.28,
) -> tuple[list[PrimitiveCollider], np.ndarray]:
    """
    Iteratively fit clean straight oriented wall segments (BoxColliders) to a 2D wall occupancy mask.
    Uses skeleton-like thinning weighting so thin flat walls and thick textured walls have equal priority.
    Returns (list of wall colliders, boolean mask of unexplained cells).
    """
    remaining = mask.copy()
    walls: list[PrimitiveCollider] = []

    iz_all, ix_all = np.nonzero(remaining)
    if len(iz_all) == 0:
        return walls, remaining

    # Use log-compressed density weights so high-density artwork doesn't drown out flat white walls
    log_density = np.log1p(np.maximum(density, 0.0))

    for _ in range(max_walls):
        iz, ix = np.nonzero(remaining)
        if len(iz) < max(6, int(min_wall_len / cell)):
            break

        pts = np.column_stack([x_min + (ix + 0.5) * cell, z_min + (iz + 0.5) * cell])
        wts = np.maximum(log_density[iz, ix], 0.5)

        theta, rho = _dominant_angle(pts, wts)
        dir_v = np.array([math.cos(theta), math.sin(theta)], dtype=np.float64)
        nrm_v = np.array([-math.sin(theta), math.cos(theta)], dtype=np.float64)

        perp = pts @ nrm_v
        in_band = np.abs(perp - rho) <= band_half_width
        if np.sum(in_band) < 5:
            break

        # Project in-band points onto line direction t and split at doorway gaps (> max_gap)
        band_pts = pts[in_band]
        band_wts = wts[in_band]
        t_vals = band_pts @ dir_v
        order = np.argsort(t_vals)
        t_sorted = t_vals[order]
        diffs = np.diff(t_sorted)
        splits = np.flatnonzero(diffs > max_gap) + 1
        groups = np.split(order, splits)

        # Pick strongest contiguous segment by length * sqrt(weight) (favors long clean walls)
        best_grp = None
        best_grp_score = -1.0
        for g in groups:
            if len(g) < 5:
                continue
            seg_len = float(t_vals[g].max() - t_vals[g].min()) + cell
            if seg_len < min_wall_len:
                continue
            score = seg_len * math.sqrt(float(np.sum(band_wts[g])))
            if score > best_grp_score:
                best_grp_score = score
                best_grp = g

        if best_grp is None:
            remaining[iz[in_band], ix[in_band]] = False
            continue

        seg_pts = band_pts[best_grp]
        seg_wts = band_wts[best_grp]

        # Refine exact line orientation via weighted PCA on this contiguous segment
        mean_pt = np.average(seg_pts, axis=0, weights=seg_wts)
        centered = seg_pts - mean_pt
        cov = (centered * seg_wts[:, None]).T @ centered / np.sum(seg_wts)
        eigvals, eigvecs = np.linalg.eigh(cov)
        major = eigvecs[:, 1]
        minor = np.array([-major[1], major[0]], dtype=np.float64)
        if major[0] < 0 or (abs(major[0]) < 1e-6 and major[1] < 0):
            major = -major
            minor = -minor

        # Re-gather all cells in `mask` along this refined line segment to get full accurate extent
        t_proj = (seg_pts - mean_pt) @ major
        p_proj = (seg_pts - mean_pt) @ minor
        t0, t1 = float(np.percentile(t_proj, 0.5)), float(np.percentile(t_proj, 99.5))
        t0 -= cell * 0.5
        t1 += cell * 0.5
        seg_len = max(min_wall_len, t1 - t0)

        p0, p1 = float(np.percentile(p_proj, 10)), float(np.percentile(p_proj, 90))
        raw_thick = (p1 - p0) + cell
        thickness = float(np.clip(raw_thick, 0.22, 0.45))
        p_mid = 0.5 * (p0 + p1)
        t_mid = 0.5 * (t0 + t1)

        center_xz = mean_pt + major * t_mid + minor * p_mid

        yaw_deg = -math.degrees(math.atan2(major[1], major[0]))
        while yaw_deg > 90.0:
            yaw_deg -= 180.0
        while yaw_deg <= -90.0:
            yaw_deg += 180.0
        # Snap near-Manhattan walls (within 2.5 deg of 0 or +-90) to exact axis angles for clean Unity colliders
        if abs(yaw_deg) <= 2.5:
            yaw_deg = 0.0
        elif abs(abs(yaw_deg) - 90.0) <= 2.5:
            yaw_deg = 90.0

        walls.append(
            PrimitiveCollider(
                name=f"Wall_{len(walls) + 1:02d}",
                type="box",
                category="wall",
                center=[float(center_xz[0]), float(ceiling_h * 0.5), float(center_xz[1])],
                rotationEuler=[0.0, float(yaw_deg), 0.0],
                size=[float(seg_len), float(ceiling_h), float(thickness)],
            )
        )

        # Erase explained cells + adjacent picture-frame / molding margin so parallel artifacts don't spawn double boxes
        rel_all = pts - center_xz
        t_all = rel_all @ major
        p_all = rel_all @ minor
        covered = (np.abs(t_all) <= seg_len * 0.5 + cell * 1.5) & (np.abs(p_all) <= max(thickness * 0.5, 0.20) + 0.26)
        remaining[iz[covered], ix[covered]] = False

    return walls, remaining


def merge_collinear_walls(walls: list[PrimitiveCollider], ceiling_h: float) -> list[PrimitiveCollider]:
    """
    Merge pairs of nearly-parallel walls that are either:
      (a) collinear & overlapping/near-touching along their length, OR
      (b) opposite faces of the same double-sided gallery partition (parallel, overlapping longitudinally, <= 0.55m apart).
    """
    if len(walls) <= 1:
        return walls

    merged = list(walls)
    changed = True
    while changed:
        changed = False
        i = 0
        while i < len(merged):
            j = i + 1
            while j < len(merged):
                a, b = merged[i], merged[j]
                ang_diff = abs(a.rotationEuler[1] - b.rotationEuler[1])
                ang_diff = min(ang_diff, 180.0 - ang_diff)
                if ang_diff <= 7.0:
                    yaw_rad = math.radians(-a.rotationEuler[1])
                    major = np.array([math.cos(yaw_rad), math.sin(yaw_rad)])
                    minor = np.array([-major[1], major[0]])
                    ca = np.array([a.center[0], a.center[2]])
                    cb = np.array([b.center[0], b.center[2]])
                    delta = cb - ca
                    perp_dist = abs(float(np.dot(delta, minor)))
                    long_dist = abs(float(np.dot(delta, major)))
                    sum_half_len = 0.5 * (a.size[0] + b.size[0])
                    # Case (a): collinear & near-touching (gap <= 0.45m, perp <= 0.35m)
                    is_collinear_join = (perp_dist <= 0.35) and (long_dist <= sum_half_len + 0.45)
                    # Case (b): double-sided partition faces (overlapping longitudinally, perp <= 0.72m)
                    overlap_len = sum_half_len - long_dist
                    min_len = min(a.size[0], b.size[0])
                    is_double_face = (perp_dist <= 0.72) and (overlap_len >= 0.45 * min_len)

                    if is_collinear_join or is_double_face:
                        wa, wb = a.size[0], b.size[0]
                        yaw_b = math.radians(-b.rotationEuler[1])
                        mb = np.array([math.cos(yaw_b), math.sin(yaw_b)])
                        if float(np.dot(major, mb)) < 0:
                            mb = -mb
                        avg_dir = major * wa + mb * wb
                        avg_dir /= np.linalg.norm(avg_dir)
                        avg_nrm = np.array([-avg_dir[1], avg_dir[0]])
                        origin = (ca * wa + cb * wb) / (wa + wb)

                        # Project all 8 corners (both faces of both boxes) onto avg_dir & avg_nrm
                        na = np.array([-major[1], major[0]])
                        nb = np.array([-mb[1], mb[0]])
                        corners = []
                        for c_pt, d_v, n_v, sz in [(ca, major, na, a.size), (cb, mb, nb, b.size)]:
                            for sx in (-0.5, 0.5):
                                for sz_s in (-0.5, 0.5):
                                    corners.append(c_pt + d_v * (sx * sz[0]) + n_v * (sz_s * sz[2]))
                        ts = [float(np.dot(pt - origin, avg_dir)) for pt in corners]
                        ps = [float(np.dot(pt - origin, avg_nrm)) for pt in corners]
                        t_mid = 0.5 * (min(ts) + max(ts))
                        p_mid = 0.5 * (min(ps) + max(ps))
                        new_len = max(ts) - min(ts)
                        new_thick = float(np.clip(max(ps) - min(ps), 0.22, 0.95))
                        new_center = origin + avg_dir * t_mid + avg_nrm * p_mid
                        new_yaw = -math.degrees(math.atan2(avg_dir[1], avg_dir[0]))
                        while new_yaw > 90.0:
                            new_yaw -= 180.0
                        while new_yaw <= -90.0:
                            new_yaw += 180.0

                        merged[i] = PrimitiveCollider(
                            name=a.name,
                            type="box",
                            category="wall",
                            center=[float(new_center[0]), float(ceiling_h * 0.5), float(new_center[1])],
                            rotationEuler=[0.0, float(new_yaw), 0.0],
                            size=[float(new_len), float(ceiling_h), float(new_thick)],
                        )
                        merged.pop(j)
                        changed = True
                        continue
                j += 1
            i += 1

    # Sort walls largest-first and renumber cleanly
    merged.sort(key=lambda w: -w.size[0])
    for idx, w in enumerate(merged):
        w.name = f"Wall_{idx + 1:02d}"
    return merged


# ---------------------------------------------------------------------------
# Rasterization, Unwalkable Closet/Parallel Block Fusion & Watertight Perimeter Sealing
# ---------------------------------------------------------------------------

def _rasterize_colliders(
    colliders: list[PrimitiveCollider],
    XX: np.ndarray,
    ZZ: np.ndarray,
    expand_m: float = 0.0,
) -> np.ndarray:
    mask = np.zeros(XX.shape, dtype=bool)
    for col in colliders:
        if col.category in ("floor", "ceiling"):
            continue
        dx = XX - col.center[0]
        dz = ZZ - col.center[2]
        if col.type == "box":
            yaw_r = math.radians(-col.rotationEuler[1])
            c, s = math.cos(yaw_r), math.sin(yaw_r)
            lx = dx * c + dz * s
            lz = -dx * s + dz * c
            mask |= (np.abs(lx) <= col.size[0] * 0.5 + expand_m) & (np.abs(lz) <= col.size[2] * 0.5 + expand_m)
        else:
            mask |= (dx * dx + dz * dz) <= (col.radius + expand_m) ** 2
    return mask


def _box_corners_xz(col: PrimitiveCollider) -> list[np.ndarray]:
    yaw_r = math.radians(-col.rotationEuler[1])
    major = np.array([math.cos(yaw_r), math.sin(yaw_r)])
    minor = np.array([-major[1], major[0]])
    c = np.array([col.center[0], col.center[2]])
    return [
        c + major * (sx * col.size[0] * 0.5) + minor * (sz * col.size[2] * 0.5)
        for sx in (-1.0, 1.0)
        for sz in (-1.0, 1.0)
    ]


def _make_merged_box(
    boxes: list[PrimitiveCollider],
    ceiling_h: float,
    name: str,
    category: str = "wall",
) -> PrimitiveCollider:
    # Orientation weighted by longest box
    longest = max(boxes, key=lambda b: b.size[0])
    yaw_r = math.radians(-longest.rotationEuler[1])
    major = np.array([math.cos(yaw_r), math.sin(yaw_r)])
    minor = np.array([-major[1], major[0]])

    all_corners = []
    for b in boxes:
        all_corners.extend(_box_corners_xz(b))
    pts = np.array(all_corners)
    origin = pts.mean(axis=0)
    ts = (pts - origin) @ major
    ps = (pts - origin) @ minor

    t_mid = 0.5 * (float(ts.min()) + float(ts.max()))
    p_mid = 0.5 * (float(ps.min()) + float(ps.max()))
    new_len = max(0.25, float(ts.max() - ts.min()))
    new_thick = max(0.25, float(ps.max() - ps.min()))
    center_xz = origin + major * t_mid + minor * p_mid

    yaw_deg = longest.rotationEuler[1]
    if abs(yaw_deg) <= 2.5:
        yaw_deg = 0.0
    elif abs(abs(yaw_deg) - 90.0) <= 2.5:
        yaw_deg = 90.0

    return PrimitiveCollider(
        name=name,
        type="box",
        category=category,
        center=[float(center_xz[0]), float(ceiling_h * 0.5), float(center_xz[1])],
        rotationEuler=[0.0, float(yaw_deg), 0.0],
        size=[float(new_len), float(ceiling_h), float(new_thick)],
    )


def _dist_point_to_box_xz(px: float, pz: float, box: PrimitiveCollider) -> float:
    yaw_r = math.radians(-box.rotationEuler[1])
    c, s = math.cos(yaw_r), math.sin(yaw_r)
    dx, dz = px - box.center[0], pz - box.center[2]
    lx = abs(dx * c + dz * s) - box.size[0] * 0.5
    lz = abs(-dx * s + dz * c) - box.size[2] * 0.5
    return math.hypot(max(0.0, lx), max(0.0, lz))


def _boxes_touch_or_close(a: PrimitiveCollider, b: PrimitiveCollider, margin: float = 0.35) -> bool:
    for pt in _box_corners_xz(a):
        if _dist_point_to_box_xz(float(pt[0]), float(pt[1]), b) <= margin:
            return True
    for pt in _box_corners_xz(b):
        if _dist_point_to_box_xz(float(pt[0]), float(pt[1]), a) <= margin:
            return True
    return False


def _fit_axis_aligned_block(boxes: list[PrimitiveCollider], ceiling_h: float, name: str) -> PrimitiveCollider:
    pts = np.array([pt for b in boxes for pt in _box_corners_xz(b)])
    x0, x1 = float(pts[:, 0].min()), float(pts[:, 0].max())
    z0, z1 = float(pts[:, 1].min()), float(pts[:, 1].max())
    return PrimitiveCollider(
        name=name,
        type="box",
        category="wall",
        center=[0.5 * (x0 + x1), ceiling_h * 0.5, 0.5 * (z0 + z1)],
        rotationEuler=[0.0, 0.0, 0.0],
        size=[max(0.25, x1 - x0), ceiling_h, max(0.25, z1 - z0)],
    )


def fuse_unwalkable_blocks_and_closets(
    walls: list[PrimitiveCollider],
    obstacles: list[PrimitiveCollider],
    main_walkable: np.ndarray,
    XX: np.ndarray,
    ZZ: np.ndarray,
    cell: float,
    ceiling_h: float,
) -> tuple[list[PrimitiveCollider], list[PrimitiveCollider]]:
    """
    1. Fuse side-by-side parallel walls OR compact touching wall clusters (like an unrecorded closet
       or thick display structure) into ONE crisp solid BoxCollider whenever the combined bounding box
       does not intrude into reachable walkable floor (`main_walkable`).
    2. Absorb any small enclosed unwalkable cavities completely surrounded by walls.
    """
    if len(walls) <= 1:
        return walls, obstacles

    # Erode walkable by 1 cell so wall edges don't block safe fusion
    walk_core = ndimage.binary_erosion(main_walkable, iterations=1)

    def is_safe_block(cand: PrimitiveCollider) -> bool:
        # Keep blocks compact (avoid swallowing large rooms)
        if max(cand.size[0], cand.size[2]) > 6.5 or min(cand.size[0], cand.size[2]) > 4.5:
            return False
        cand_mask = _rasterize_colliders([cand], XX, ZZ, expand_m=-cell * 0.5)
        total_cells = int(np.sum(cand_mask))
        if total_cells <= 0:
            return False
        walk_intrusion = int(np.sum(cand_mask & walk_core))
        return walk_intrusion <= max(4, int(0.03 * total_cells))

    # Pass 1: Fuse compact touching clusters of interior walls (e.g. unrecorded closets & display islands)
    # Exclude long perimeter walls (> 7m) so they remain crisp long walls
    merged = list(walls)
    changed = True
    while changed:
        changed = False
        i = 0
        while i < len(merged):
            if max(merged[i].size[0], merged[i].size[2]) > 6.5:
                i += 1
                continue
            j = i + 1
            while j < len(merged):
                if max(merged[j].size[0], merged[j].size[2]) > 6.5:
                    j += 1
                    continue
                a, b = merged[i], merged[j]

                # Check if touching/nearby OR parallel within 2.5m
                touching = _boxes_touch_or_close(a, b, margin=0.45)
                ang_diff = abs(a.rotationEuler[1] - b.rotationEuler[1])
                ang_diff = min(ang_diff, 180.0 - ang_diff)
                parallel_near = False
                if ang_diff <= 15.0:
                    yaw_r = math.radians(-a.rotationEuler[1])
                    major = np.array([math.cos(yaw_r), math.sin(yaw_r)])
                    minor = np.array([-major[1], major[0]])
                    delta = np.array([b.center[0] - a.center[0], b.center[2] - a.center[2]])
                    perp_dist = abs(float(np.dot(delta, minor)))
                    long_dist = abs(float(np.dot(delta, major)))
                    overlap = 0.5 * (a.size[0] + b.size[0]) - long_dist
                    parallel_near = (perp_dist <= 0.5 * (a.size[2] + b.size[2]) + 2.5) and (overlap >= 0.30 * min(a.size[0], b.size[0]))

                if touching or parallel_near:
                    # Prefer clean axis-aligned block for thick blocks (> 0.9m) or non-parallel closet clusters
                    if ang_diff > 15.0 or (a.rotationEuler[1] in (0.0, 90.0) and b.rotationEuler[1] in (0.0, 90.0)):
                        cand = _fit_axis_aligned_block([a, b], ceiling_h, a.name)
                    else:
                        cand = _make_merged_box([a, b], ceiling_h, a.name, "wall")
                    if is_safe_block(cand):
                        merged[i] = cand
                        merged.pop(j)
                        changed = True
                        continue
                j += 1
            i += 1

    # Remove any small obstacles now completely inside a fused block
    keep_obs = []
    for ob in obstacles:
        swallowed = any(
            _dist_point_to_box_xz(ob.center[0], ob.center[2], w) <= 0.15
            for w in merged
        )
        if not swallowed:
            keep_obs.append(ob)
    obstacles = keep_obs

    merged.sort(key=lambda w: -(w.size[0] * w.size[2]))
    for idx, w in enumerate(merged):
        w.name = f"Wall_{idx + 1:02d}"
    return merged, obstacles


def _rdp_simplify(pts: np.ndarray, epsilon: float) -> np.ndarray:
    """Ramer-Douglas-Peucker polyline simplification for 2D points (N, 2)."""
    if len(pts) <= 2:
        return pts
    start, end = pts[0], pts[-1]
    vec = end - start
    vlen = float(np.linalg.norm(vec))
    if vlen < 1e-8:
        dists = np.linalg.norm(pts - start, axis=1)
    else:
        rel = pts - start
        dists = np.abs(rel[:, 0] * vec[1] - rel[:, 1] * vec[0]) / vlen
    idx = int(np.argmax(dists))
    if float(dists[idx]) > epsilon:
        left = _rdp_simplify(pts[: idx + 1], epsilon)
        right = _rdp_simplify(pts[idx:], epsilon)
        return np.vstack([left[:-1], right])
    return np.vstack([start, end])


def _segment_to_wall_box(p0: np.ndarray, p1: np.ndarray, ceiling_h: float, thickness: float = 0.32, extend: float = 0.25) -> PrimitiveCollider:
    vec = p1 - p0
    seg_len = max(0.30, float(np.linalg.norm(vec))) + extend
    direction = vec / max(1e-8, float(np.linalg.norm(vec)))
    center_xz = 0.5 * (p0 + p1)
    yaw_deg = -math.degrees(math.atan2(direction[1], direction[0]))
    while yaw_deg > 90.0:
        yaw_deg -= 180.0
    while yaw_deg <= -90.0:
        yaw_deg += 180.0
    if abs(yaw_deg) <= 3.0:
        yaw_deg = 0.0
    elif abs(abs(yaw_deg) - 90.0) <= 3.0:
        yaw_deg = 90.0
    return PrimitiveCollider(
        name="PerimeterWall",
        type="box",
        category="wall",
        center=[float(center_xz[0]), ceiling_h * 0.5, float(center_xz[1])],
        rotationEuler=[0.0, float(yaw_deg), 0.0],
        size=[float(seg_len), ceiling_h, float(thickness)],
    )


def seal_perimeter_gaps_watertight(
    walls: list[PrimitiveCollider],
    obstacles: list[PrimitiveCollider],
    all_splats_mask: np.ndarray,
    XX: np.ndarray,
    ZZ: np.ndarray,
    x_min: float,
    z_min: float,
    cell: float,
    ceiling_h: float,
    spawn_cell: tuple[int, int],
) -> tuple[list[PrimitiveCollider], bool]:
    """
    Guarantees an interior splat has NO open perimeter gaps allowing the player to exit into void.
    Uses the full floor-to-ceiling splat footprint (immune to sparse reflective floor patches!),
    smooths it into a clean outer building envelope, seals ONLY outer perimeter gaps with long
    RDP-simplified straight walls, and mathematically verifies watertightness via flood-fill.
    """
    H, W = all_splats_mask.shape
    sz_i, sx_i = spawn_cell
    struct3 = np.ones((3, 3), dtype=bool)
    # ~1.0m closing disk fills any sparse reflective floor/ceiling patches inside rooms completely
    r_close = max(4, int(round(0.95 / cell)))
    yy, xx = np.ogrid[-r_close : r_close + 1, -r_close : r_close + 1]
    close_disk = (xx * xx + yy * yy) <= (r_close * r_close)

    # Smooth outer building footprint from ALL floor-to-ceiling splats + existing walls
    col_init = _rasterize_colliders(walls + obstacles, XX, ZZ, expand_m=0.0)
    building_hull = ndimage.binary_closing(all_splats_mask | col_init, structure=close_disk)
    building_hull = ndimage.binary_fill_holes(building_hull)
    # Light opening trims ragged exterior wispy lobes
    r_open = max(2, int(round(0.45 / cell)))
    yy_o, xx_o = np.ogrid[-r_open : r_open + 1, -r_open : r_open + 1]
    open_disk = (xx_o * xx_o + yy_o * yy_o) <= (r_open * r_open)
    building_hull = ndimage.binary_opening(building_hull, structure=open_disk)
    building_hull = ndimage.binary_fill_holes(building_hull)

    lbl_fh, n_fh = ndimage.label(building_hull)
    if lbl_fh[sz_i, sx_i] > 0:
        interior_hull = lbl_fh == lbl_fh[sz_i, sx_i]
    elif n_fh > 0:
        sizes = ndimage.sum(building_hull, lbl_fh, range(1, n_fh + 1))
        interior_hull = lbl_fh == (int(np.argmax(sizes)) + 1)
    else:
        return walls, False

    all_walls = list(walls)

    def check_watertight(cur_walls: list[PrimitiveCollider]) -> tuple[bool, np.ndarray]:
        col_m = _rasterize_colliders(cur_walls + obstacles, XX, ZZ, expand_m=0.0)
        free = ~col_m
        if not free[sz_i, sx_i]:
            return True, col_m
        lbl_f, _ = ndimage.label(free)
        sp_lbl = int(lbl_f[sz_i, sx_i])
        touches_border = (
            np.any(lbl_f[0, :] == sp_lbl)
            or np.any(lbl_f[-1, :] == sp_lbl)
            or np.any(lbl_f[:, 0] == sp_lbl)
            or np.any(lbl_f[:, -1] == sp_lbl)
        )
        return (not touches_border), col_m

    watertight, col_mask = check_watertight(all_walls)
    if watertight:
        return all_walls, True

    # Step 1: Identify unsealed OUTER perimeter ring of the building hull
    perim_ring = ndimage.binary_dilation(interior_hull, structure=struct3, iterations=1) & (~interior_hull)
    free_in = interior_hull & (~col_mask)
    lbl_in, _ = ndimage.label(free_in)
    reachable_in = (lbl_in == lbl_in[sz_i, sx_i]) if lbl_in[sz_i, sx_i] > 0 else free_in

    # Only seal outer perimeter pixels reachable from inside AND not already covered by a wall within 2 cells
    open_gaps = (
        perim_ring
        & ndimage.binary_dilation(reachable_in, structure=struct3, iterations=2)
        & (~ndimage.binary_dilation(col_mask, structure=struct3, iterations=2))
    )

    if np.any(open_gaps):
        lbl_g, n_g = ndimage.label(ndimage.binary_dilation(open_gaps, structure=struct3, iterations=2))
        for gid in range(1, n_g + 1):
            arc_mask = (lbl_g == gid) & open_gaps
            iz, ix = np.nonzero(arc_mask)
            if len(iz) < 2:
                continue
            pts = np.column_stack([XX[iz, ix], ZZ[iz, ix]])
            centroid = pts.mean(axis=0)
            start_idx = int(np.argmax(np.linalg.norm(pts - centroid, axis=1)))
            ordered = [pts[start_idx]]
            used = np.zeros(len(pts), dtype=bool)
            used[start_idx] = True
            cur = pts[start_idx]
            for _ in range(len(pts) - 1):
                dists = np.linalg.norm(pts - cur, axis=1)
                dists[used] = 1e9
                nxt = int(np.argmin(dists))
                if dists[nxt] > 0.85:
                    if len(ordered) >= 2:
                        poly = _rdp_simplify(np.array(ordered), epsilon=0.65)
                        for k in range(len(poly) - 1):
                            if float(np.linalg.norm(poly[k + 1] - poly[k])) >= 0.25:
                                all_walls.append(_segment_to_wall_box(poly[k], poly[k + 1], ceiling_h, thickness=0.35, extend=0.45))
                    ordered = [pts[nxt]]
                else:
                    ordered.append(pts[nxt])
                used[nxt] = True
                cur = pts[nxt]

            if len(ordered) >= 2:
                poly = _rdp_simplify(np.array(ordered), epsilon=0.65)
                for k in range(len(poly) - 1):
                    if float(np.linalg.norm(poly[k + 1] - poly[k])) >= 0.25:
                        all_walls.append(_segment_to_wall_box(poly[k], poly[k + 1], ceiling_h, thickness=0.35, extend=0.45))

    all_walls = merge_collinear_walls(all_walls, ceiling_h)
    watertight, col_mask = check_watertight(all_walls)

    # Step 2: Targeted thin-segment leak sealer if any small doorway/corner gap still leaks
    for _ in range(10):
        if watertight:
            break
        free = ~col_mask
        lbl_f, _ = ndimage.label(free)
        sp_lbl = int(lbl_f[sz_i, sx_i])
        escaped = lbl_f == sp_lbl
        leak_cells = escaped & perim_ring & (~col_mask)
        if not np.any(leak_cells):
            break
        lbl_lk, n_lk = ndimage.label(ndimage.binary_dilation(leak_cells, structure=struct3, iterations=1))
        for lid in range(1, min(n_lk + 1, 12)):
            iz, ix = np.nonzero((lbl_lk == lid) & leak_cells)
            if len(iz) == 0:
                continue
            pts = np.column_stack([XX[iz, ix], ZZ[iz, ix]])
            if len(pts) == 1:
                p = pts[0]
                all_walls.append(
                    PrimitiveCollider(
                        name="CornerSeal",
                        type="box",
                        category="wall",
                        center=[float(p[0]), ceiling_h * 0.5, float(p[1])],
                        rotationEuler=[0.0, 0.0, 0.0],
                        size=[0.45, ceiling_h, 0.45],
                    )
                )
            else:
                mean_p = pts.mean(axis=0)
                centered = pts - mean_p
                _, evecs = np.linalg.eigh(centered.T @ centered)
                major = evecs[:, 1]
                t = centered @ major
                p0 = mean_p + major * float(t.min())
                p1 = mean_p + major * float(t.max())
                all_walls.append(_segment_to_wall_box(p0, p1, ceiling_h, thickness=0.35, extend=0.45))
        all_walls = merge_collinear_walls(all_walls, ceiling_h)
        watertight, col_mask = check_watertight(all_walls)

    all_walls.sort(key=lambda w: -(w.size[0] * w.size[2]))
    for idx, w in enumerate(all_walls):
        w.name = f"Wall_{idx + 1:02d}"
    return all_walls, watertight


# ---------------------------------------------------------------------------
# Isolated Obstacle Extraction (Pillars, Pedestals, Sculptures)
# ---------------------------------------------------------------------------

def fit_obstacles_from_remaining(
    remaining_mask: np.ndarray,
    all_pts: np.ndarray,
    walls: list[PrimitiveCollider],
    x_min: float,
    z_min: float,
    cell: float,
    ceiling_h: float,
    max_obstacles: int = 12,
) -> list[PrimitiveCollider]:
    """Fit BoxCollider, CapsuleCollider, or SphereCollider to isolated unexplained interior blobs."""
    # First clear any remaining pixels that lie inside or immediately glued to merged wall boxes
    if walls:
        H_m, W_m = remaining_mask.shape
        gx = x_min + (np.arange(W_m) + 0.5) * cell
        gz = z_min + (np.arange(H_m) + 0.5) * cell
        XX, ZZ = np.meshgrid(gx, gz)
        cleaned = remaining_mask.copy()
        for w in walls:
            yaw_r = math.radians(-w.rotationEuler[1])
            c, s = math.cos(yaw_r), math.sin(yaw_r)
            dx = XX - w.center[0]
            dz = ZZ - w.center[2]
            lx = dx * c + dz * s
            lz = -dx * s + dz * c
            cleaned &= ~((np.abs(lx) <= w.size[0] * 0.5 + 0.18) & (np.abs(lz) <= w.size[2] * 0.5 + 0.25))
    else:
        cleaned = remaining_mask

    labeled, n_comp = ndimage.label(cleaned)
    if n_comp == 0:
        return []

    obstacles: list[PrimitiveCollider] = []
    comp_sizes = ndimage.sum(cleaned, labeled, range(1, n_comp + 1))
    order = np.argsort(comp_sizes)[::-1]

    for comp_idx in order:
        label_id = int(comp_idx) + 1
        area_cells = float(comp_sizes[comp_idx])
        area_m2 = area_cells * cell * cell
        # Skip small residual wall fringes / noisy leftovers
        if area_m2 < 0.16:
            continue
        if len(obstacles) >= max_obstacles:
            break

        iz, ix = np.nonzero(labeled == label_id)
        pts = np.column_stack([x_min + (ix + 0.5) * cell, z_min + (iz + 0.5) * cell])
        mean_xz = pts.mean(axis=0)
        centered = pts - mean_xz
        cov = np.cov(centered.T) if len(pts) >= 3 else np.eye(2) * (cell * cell)
        eigvals, eigvecs = np.linalg.eigh(cov)
        major = eigvecs[:, 1]
        minor = np.array([-major[1], major[0]])

        t = centered @ major
        p = centered @ minor
        ext_a = float(t.max() - t.min()) + cell
        ext_b = float(p.max() - p.min()) + cell
        center_xz = mean_xz + major * (0.5 * (t.min() + t.max())) + minor * (0.5 * (p.min() + p.max()))

        aspect = max(ext_a, ext_b) / max(0.05, min(ext_a, ext_b))
        rect_fill = area_m2 / max(1e-4, ext_a * ext_b)

        # Check actual 3D vertical extent of splats inside this footprint
        in_foot = (
            (np.abs(all_pts[:, 0] - center_xz[0]) <= max(ext_a, ext_b) * 0.6)
            & (np.abs(all_pts[:, 2] - center_xz[1]) <= max(ext_a, ext_b) * 0.6)
            & (all_pts[:, 1] >= 0.1)
            & (all_pts[:, 1] <= ceiling_h)
        )
        if np.sum(in_foot) >= 15:
            y_lo = float(np.percentile(all_pts[in_foot, 1], 5))
            y_hi = float(np.percentile(all_pts[in_foot, 1], 95))
        else:
            y_lo, y_hi = 0.0, ceiling_h
        h_span = max(0.4, y_hi - y_lo)

        # Classify primitive type:
        # 1. Compact floating/low spherical object -> SphereCollider
        if aspect < 1.35 and max(ext_a, ext_b) < 1.1 and y_lo > 0.35 and h_span < 1.2:
            rad = float(np.clip(0.5 * max(ext_a, ext_b, h_span), 0.15, 0.75))
            obstacles.append(
                PrimitiveCollider(
                    name=f"Obstacle_Sphere_{len(obstacles) + 1:02d}",
                    type="sphere",
                    category="obstacle",
                    center=[float(center_xz[0]), float(0.5 * (y_lo + y_hi)), float(center_xz[1])],
                    radius=rad,
                )
            )
        # 2. Round pillar / column / cylindrical pedestal -> CapsuleCollider
        elif aspect < 1.40 and max(ext_a, ext_b) < 1.5 and rect_fill < 0.86:
            rad = float(np.clip(0.25 * (ext_a + ext_b), 0.15, 0.75))
            cap_h = float(ceiling_h if y_hi > 1.7 else max(2.0 * rad, y_hi))
            obstacles.append(
                PrimitiveCollider(
                    name=f"Pillar_{len(obstacles) + 1:02d}",
                    type="capsule",
                    category="obstacle",
                    center=[float(center_xz[0]), float(cap_h * 0.5), float(center_xz[1])],
                    radius=rad,
                    height=cap_h,
                )
            )
        # 3. Rectangular pedestal / partial wall / plinth -> oriented BoxCollider (floor-to-ceiling if tall)
        else:
            yaw_deg = -math.degrees(math.atan2(major[1], major[0]))
            while yaw_deg > 90.0:
                yaw_deg -= 180.0
            while yaw_deg <= -90.0:
                yaw_deg += 180.0
            box_h = float(ceiling_h)
            obstacles.append(
                PrimitiveCollider(
                    name=f"Obstacle_Box_{len(obstacles) + 1:02d}",
                    type="box",
                    category="obstacle",
                    center=[float(center_xz[0]), float(box_h * 0.5), float(center_xz[1])],
                    rotationEuler=[0.0, float(yaw_deg), 0.0],
                    size=[float(max(0.22, ext_a)), float(box_h), float(max(0.22, ext_b))],
                )
            )

    return obstacles


# ---------------------------------------------------------------------------
# Main Extraction Pipeline
# ---------------------------------------------------------------------------

def extract_colliders(
    pos: np.ndarray,
    opacity: np.ndarray,
    scale_max: np.ndarray,
    cell_size: float = 0.08,
    wall_y_min: float = 0.25,
    wall_y_max: float = 2.30,
    max_walls: int = 36,
) -> tuple[dict, dict]:
    """Extract Floor, Ceiling, Wall, and Obstacle colliders in Unity LH Y-Up local coordinates."""
    t0 = time.perf_counter()

    # Keep all finite non-giant splats; use gentle opacity cutoff so flat white walls
    # (represented by fewer, larger Gaussians) are preserved cleanly alongside textured walls!
    finite = np.isfinite(pos).all(axis=1) & (scale_max <= 0.75)
    pos_f = pos[finite]
    op_f = opacity[finite]
    smax_f = scale_max[finite]

    # Adaptive minimum opacity (handles both GalleryTest1/2 and dense low-alpha GalleryTest3)
    op_thresh = float(np.clip(np.percentile(op_f, 45), 0.04, 0.14))
    conf = op_f >= op_thresh
    if np.sum(conf) < 5000:
        conf = op_f >= float(np.percentile(op_f, 30))
    pts = pos_f[conf]
    ops = op_f[conf]
    smax = smax_f[conf]

    ceiling_h = detect_ceiling_height(pos_f, op_f, smax_f)

    # Core XZ bounding box from 0.3rd..99.7th percentile of floor + wall splats
    interior_band = pts[(pts[:, 1] >= -0.25) & (pts[:, 1] <= ceiling_h + 0.2)]
    x_lo, x_hi = np.percentile(interior_band[:, 0], [0.3, 99.7])
    z_lo, z_hi = np.percentile(interior_band[:, 2], [0.3, 99.7])
    pad = 0.8
    x_min, x_max = float(x_lo - pad), float(x_hi + pad)
    z_min, z_max = float(z_lo - pad), float(z_hi + pad)

    W = int(math.ceil((x_max - x_min) / cell_size))
    H = int(math.ceil((z_max - z_min) / cell_size))

    # Build multi-stratum 2D occupancy grid for wall band [wall_y_min, wall_y_max]
    # Weight splats by opacity * scale_boost so large flat-wall Gaussians count properly!
    n_strata = 5
    strata_edges = np.linspace(wall_y_min, wall_y_max, n_strata + 1)
    strata_hit = np.zeros((n_strata, H, W), dtype=bool)
    wall_density = np.zeros((H, W), dtype=np.float32)

    wall_sel = (
        (pts[:, 1] >= wall_y_min) & (pts[:, 1] <= wall_y_max)
        & (pts[:, 0] >= x_min) & (pts[:, 0] < x_max)
        & (pts[:, 2] >= z_min) & (pts[:, 2] < z_max)
    )
    wpts = pts[wall_sel]
    # Boost contribution of larger planar wall splats (clamped at 0.25m)
    w_scale_boost = np.clip(smax[wall_sel] / 0.035, 0.5, 7.0)
    wops = ops[wall_sel] * w_scale_boost

    wix = np.clip(((wpts[:, 0] - x_min) / cell_size).astype(np.int32), 0, W - 1)
    wiz = np.clip(((wpts[:, 2] - z_min) / cell_size).astype(np.int32), 0, H - 1)
    np.add.at(wall_density, (wiz, wix), wops)

    # Low density threshold + multi-stratum vertical continuity check (>= 2 strata)
    # This cleanly preserves thin flat white walls while still rejecting floating mid-air speckles!
    nonzero_d = wall_density[wall_density > 0]
    dens_thresh = float(np.percentile(nonzero_d, 15)) if len(nonzero_d) > 100 else 0.3
    dens_thresh = max(dens_thresh, 0.20)

    for s in range(n_strata):
        sm = (wpts[:, 1] >= strata_edges[s]) & (wpts[:, 1] < strata_edges[s + 1])
        s_grid = np.zeros((H, W), dtype=np.float32)
        np.add.at(s_grid, (wiz[sm], wix[sm]), wops[sm])
        # Dilate each stratum by 1 cell (8cm) so flat walls with sparse large splats connect vertically
        strata_hit[s] = ndimage.binary_dilation(s_grid >= (dens_thresh * 0.20), iterations=1)

    strata_count = np.sum(strata_hit, axis=0)
    # Require >= 2 strata hit AND density support (or >= 3 strata hit even if lightly sampled)
    raw_mask = ((wall_density >= dens_thresh) & (strata_count >= 2)) | (strata_count >= 3)

    # Morphological closing bridges small 1-2 cell holes in sparse white walls; light opening removes single-pixel twigs
    struct3 = np.ones((3, 3), dtype=bool)
    smooth_mask = ndimage.binary_closing(raw_mask, structure=struct3, iterations=2)
    # Keep thin 1-2 cell walls intact: instead of aggressive binary_opening, remove small connected noise blobs!
    lbl, n_lbl = ndimage.label(smooth_mask)
    if n_lbl > 0:
        sizes = ndimage.sum(smooth_mask, lbl, range(1, n_lbl + 1))
        min_cells = max(5, int(round(0.08 / (cell_size * cell_size))))
        keep = np.zeros(n_lbl + 1, dtype=bool)
        for i, sz in enumerate(sizes):
            if sz >= min_cells:
                keep[i + 1] = True
        smooth_mask = keep[lbl]

    # Floor occupancy map (for accurate floor collider bounds & safe spawn point!)
    floor_sel = (
        (pts[:, 1] >= -0.20) & (pts[:, 1] <= 0.20)
        & (pts[:, 0] >= x_min) & (pts[:, 0] < x_max)
        & (pts[:, 2] >= z_min) & (pts[:, 2] < z_max)
    )
    fpts = pts[floor_sel]
    floor_density = np.zeros((H, W), dtype=np.float32)
    if len(fpts) > 0:
        fix = np.clip(((fpts[:, 0] - x_min) / cell_size).astype(np.int32), 0, W - 1)
        fiz = np.clip(((fpts[:, 2] - z_min) / cell_size).astype(np.int32), 0, H - 1)
        np.add.at(floor_density, (fiz, fix), 1.0)
    floor_mask = ndimage.binary_closing(floor_density >= 1.0, structure=struct3, iterations=3)

    # Extract straight wall BoxColliders
    walls, remaining = extract_wall_segments_from_mask(
        smooth_mask,
        wall_density,
        x_min,
        z_min,
        cell_size,
        ceiling_h,
        max_walls=max_walls,
    )
    walls = merge_collinear_walls(walls, ceiling_h)

    # Fit isolated interior obstacles (pillars / pedestals / sculptures) to remaining blobs
    obstacles = fit_obstacles_from_remaining(remaining, pts, walls, x_min, z_min, cell_size, ceiling_h)

    # Coordinate meshgrid for walkable-floor analysis, block fusion, and watertight perimeter sealing
    gx = x_min + (np.arange(W) + 0.5) * cell_size
    gz = z_min + (np.arange(H) + 0.5) * cell_size
    XX, ZZ = np.meshgrid(gx, gz)

    # Compute main reachable walkable interior floor region
    initial_blocked = smooth_mask | _rasterize_colliders(walls + obstacles, XX, ZZ, expand_m=0.08)
    walkable_all = floor_mask & (~initial_blocked)
    if np.any(walkable_all):
        lbl_w, n_w = ndimage.label(walkable_all)
        w_sizes = ndimage.sum(walkable_all, lbl_w, range(1, n_w + 1))
        main_walkable = lbl_w == (int(np.argmax(w_sizes)) + 1)
        # Also include any large secondary walkable rooms (>= 4 m^2)
        for wi, wsz in enumerate(w_sizes):
            if wsz * cell_size * cell_size >= 4.0:
                main_walkable |= lbl_w == (wi + 1)
    else:
        main_walkable = walkable_all

    # Pick initial open-floor spawn seed inside main_walkable
    if np.any(main_walkable):
        dist_m = ndimage.distance_transform_edt(main_walkable) * cell_size
        cx_g = float(XX[main_walkable].mean())
        cz_g = float(ZZ[main_walkable].mean())
        score = dist_m - 0.05 * np.hypot(XX - cx_g, ZZ - cz_g)
        score[~main_walkable] = -1e9
        best_flat = int(np.argmax(score))
        sz_i, sx_i = divmod(best_flat, W)
    else:
        sz_i, sx_i = H // 2, W // 2

    # Fuse side-by-side parallel walls and unrecorded closets into larger solid block colliders
    walls, obstacles = fuse_unwalkable_blocks_and_closets(
        walls, obstacles, main_walkable, XX, ZZ, cell_size, ceiling_h
    )

    # Build full floor-to-ceiling splat footprint (immune to sparse reflective floor patches!)
    all_sel = (
        (pts[:, 1] >= -0.30) & (pts[:, 1] <= ceiling_h + 0.35)
        & (pts[:, 0] >= x_min) & (pts[:, 0] < x_max)
        & (pts[:, 2] >= z_min) & (pts[:, 2] < z_max)
    )
    apts = pts[all_sel]
    all_splats_density = np.zeros((H, W), dtype=np.float32)
    if len(apts) > 0:
        aix = np.clip(((apts[:, 0] - x_min) / cell_size).astype(np.int32), 0, W - 1)
        aiz = np.clip(((apts[:, 2] - z_min) / cell_size).astype(np.int32), 0, H - 1)
        np.add.at(all_splats_density, (aiz, aix), 1.0)
    all_splats_mask = all_splats_density >= 2.0

    # Seal any perimeter openings into void so the interior is 100% watertight
    walls, is_watertight = seal_perimeter_gaps_watertight(
        walls, obstacles, all_splats_mask, XX, ZZ, x_min, z_min, cell_size, ceiling_h, (sz_i, sx_i)
    )

    # Build Floor & Ceiling BoxColliders tightly covering all final walls + floor footprint + 0.5m margin
    final_col_mask = _rasterize_colliders(walls + obstacles, XX, ZZ, expand_m=0.0)
    union_mask = smooth_mask | floor_mask | final_col_mask
    uiz, uix = np.nonzero(union_mask)
    if len(uix) > 0:
        fx0 = x_min + float(uix.min()) * cell_size - 0.5
        fx1 = x_min + float(uix.max() + 1) * cell_size + 0.5
        fz0 = z_min + float(uiz.min()) * cell_size - 0.5
        fz1 = z_min + float(uiz.max() + 1) * cell_size + 0.5
    else:
        fx0, fx1, fz0, fz1 = x_min, x_max, z_min, z_max

    floor_thick = 0.20
    floor_col = PrimitiveCollider(
        name="Floor",
        type="box",
        category="floor",
        center=[0.5 * (fx0 + fx1), -floor_thick * 0.5, 0.5 * (fz0 + fz1)],
        rotationEuler=[0.0, 0.0, 0.0],
        size=[fx1 - fx0, floor_thick, fz1 - fz0],
    )
    ceiling_col = PrimitiveCollider(
        name="Ceiling",
        type="box",
        category="ceiling",
        center=[0.5 * (fx0 + fx1), ceiling_h + floor_thick * 0.5, 0.5 * (fz0 + fz1)],
        rotationEuler=[0.0, 0.0, 0.0],
        size=[fx1 - fx0, floor_thick, fz1 - fz0],
    )

    # Recompute final safe interior player spawn point against final colliders
    final_walkable = floor_mask & (~_rasterize_colliders(walls + obstacles, XX, ZZ, expand_m=0.15))
    if np.any(final_walkable):
        dist_m = ndimage.distance_transform_edt(final_walkable) * cell_size
        cx_g, cz_g = 0.5 * (fx0 + fx1), 0.5 * (fz0 + fz1)
        score = dist_m - 0.06 * np.hypot(XX - cx_g, ZZ - cz_g)
        score[~final_walkable] = -1e9
        best_flat = int(np.argmax(score))
        sz_i, sx_i = divmod(best_flat, W)
        spawn = [round(float(gx[sx_i]), 3), 0.0, round(float(gz[sz_i]), 3)]
        spawn_clear = round(float(dist_m[sz_i, sx_i]), 2)
    else:
        spawn = [round(0.5 * (fx0 + fx1), 3), 0.0, round(0.5 * (fz0 + fz1), 3)]
        spawn_clear = 0.0

    all_colliders = [floor_col, ceiling_col] + walls + obstacles
    result = {
        "version": 1,
        "coordinateSystem": "unity_lh_yup",
        "watertight": bool(is_watertight),
        "floorY": 0.0,
        "ceilingY": round(float(ceiling_h), 3),
        "suggestedSpawnPoint": spawn,
        "suggestedSpawnClearance": spawn_clear,
        "boundsMin": [round(fx0, 3), 0.0, round(fz0, 3)],
        "boundsMax": [round(fx1, 3), round(float(ceiling_h), 3), round(fz1, 3)],
        "colliders": [c.to_dict() for c in all_colliders],
    }

    debug_state = {
        "x_min": x_min,
        "z_min": z_min,
        "cell_size": cell_size,
        "W": W,
        "H": H,
        "wall_density": wall_density,
        "smooth_mask": smooth_mask,
        "floor_mask": floor_mask,
        "pts": pts,
        "ceiling_h": ceiling_h,
        "wall_y_min": wall_y_min,
        "wall_y_max": wall_y_max,
        "colliders": all_colliders,
        "spawn": spawn,
        "watertight": bool(is_watertight),
    }

    print(
        f"[colliders] ceiling={ceiling_h:.2f}m | watertight={is_watertight} | "
        f"1 floor + 1 ceiling + {len(walls)} walls + {len(obstacles)} obstacles = {len(all_colliders)} total | "
        f"spawn={spawn} (clearance={spawn_clear}m) in {time.perf_counter() - t0:.2f}s"
    )
    return result, debug_state


# ---------------------------------------------------------------------------
# Visual Debug Overlay PNG (Top-Down + Side Elevation)
# ---------------------------------------------------------------------------

def render_debug_png(debug_state: dict, out_png: str, title: str = "") -> None:
    from PIL import Image, ImageDraw

    x_min = debug_state["x_min"]
    z_min = debug_state["z_min"]
    cell = debug_state["cell_size"]
    W = debug_state["W"]
    H = debug_state["H"]
    wall_density = debug_state["wall_density"]
    smooth_mask = debug_state["smooth_mask"]
    floor_mask = debug_state["floor_mask"]
    colliders: list[PrimitiveCollider] = debug_state["colliders"]
    spawn = debug_state["spawn"]

    scale = max(2, min(5, int(900 / max(W, H))))
    img_w = W * scale
    img_h = H * scale
    elev_w = 340
    margin = 20
    canvas = Image.new("RGB", (img_w + elev_w + margin * 3, max(img_h, 420) + margin * 2 + 28), (18, 20, 26))

    # Build top-down raster image (Z increases UP on image so it matches Unity top-down +Z north, +X east)
    top_arr = np.zeros((H, W, 3), dtype=np.uint8)
    top_arr[:, :] = (24, 27, 34)
    # Subtle dark blue for detected floor
    top_arr[floor_mask] = (34, 44, 58)
    # Grayscale/cyan wall splat density
    if wall_density.max() > 0:
        norm_d = np.clip(np.log1p(wall_density) / np.log1p(float(np.percentile(wall_density[wall_density > 0], 98))), 0.0, 1.0)
        d_u8 = (norm_d * 210).astype(np.uint8)
        mask_nz = wall_density > 0
        top_arr[mask_nz, 0] = np.maximum(top_arr[mask_nz, 0], (d_u8[mask_nz] * 0.45).astype(np.uint8))
        top_arr[mask_nz, 1] = np.maximum(top_arr[mask_nz, 1], (d_u8[mask_nz] * 0.85).astype(np.uint8))
        top_arr[mask_nz, 2] = np.maximum(top_arr[mask_nz, 2], d_u8[mask_nz])
    # Slight tint for smoothed occupancy mask
    top_arr[smooth_mask, 0] = np.minimum(255, top_arr[smooth_mask, 0].astype(np.int32) + 45).astype(np.uint8)

    # Flip vertically so +Z points upward on screen
    top_img = Image.fromarray(top_arr[::-1, :, :]).resize((img_w, img_h), Image.Resampling.NEAREST)
    ox, oy = margin, margin + 26
    canvas.paste(top_img, (ox, oy))

    draw = ImageDraw.Draw(canvas, "RGBA")

    def world_to_px(wx: float, wz: float) -> tuple[float, float]:
        px = ox + (wx - x_min) / cell * scale
        py = oy + (H - (wz - z_min) / cell) * scale
        return (px, py)

    # Draw colliders
    for col in colliders:
        if col.category == "ceiling":
            continue
        if col.category == "floor":
            hx, hz = col.size[0] * 0.5, col.size[2] * 0.5
            p0 = world_to_px(col.center[0] - hx, col.center[2] + hz)
            p1 = world_to_px(col.center[0] + hx, col.center[2] - hz)
            draw.rectangle([p0, p1], outline=(80, 160, 255, 190), width=2)
            continue

        if col.type == "box":
            yaw_r = math.radians(-col.rotationEuler[1])
            major = np.array([math.cos(yaw_r), math.sin(yaw_r)])
            minor = np.array([-major[1], major[0]])
            cx, cz = col.center[0], col.center[2]
            hx, hz = col.size[0] * 0.5, col.size[2] * 0.5
            corners = [
                world_to_px(cx + sx * hx * major[0] + sz * hz * minor[0], cz + sx * hx * major[1] + sz * hz * minor[1])
                for sx, sz in [(-1, -1), (1, -1), (1, 1), (-1, 1)]
            ]
            if col.category == "wall":
                fill, outline = (40, 235, 110, 90), (50, 255, 130, 255)
            else:
                fill, outline = (255, 165, 40, 100), (255, 185, 60, 255)
            draw.polygon(corners, fill=fill, outline=outline)
            draw.line(corners + [corners[0]], fill=outline, width=2)
        elif col.type in ("capsule", "sphere"):
            cx, cz = col.center[0], col.center[2]
            r_px = col.radius / cell * scale
            pc = world_to_px(cx, cz)
            bbox = [pc[0] - r_px, pc[1] - r_px, pc[0] + r_px, pc[1] + r_px]
            if col.type == "capsule":
                draw.ellipse(bbox, fill=(235, 70, 235, 100), outline=(255, 110, 255, 255), width=2)
            else:
                draw.ellipse(bbox, fill=(255, 235, 50, 100), outline=(255, 245, 90, 255), width=2)

    # Draw suggested spawn point
    sp = world_to_px(spawn[0], spawn[2])
    r_sp = max(6, int(0.35 / cell * scale))
    draw.ellipse([sp[0] - r_sp, sp[1] - r_sp, sp[0] + r_sp, sp[1] + r_sp], fill=(255, 60, 60, 150), outline=(255, 255, 255, 255), width=2)
    draw.line([(sp[0] - r_sp - 4, sp[1]), (sp[0] + r_sp + 4, sp[1])], fill=(255, 90, 90, 255), width=2)
    draw.line([(sp[0], sp[1] - r_sp - 4), (sp[0], sp[1] + r_sp + 4)], fill=(255, 90, 90, 255), width=2)

    # Draw side elevation Y-histogram on right panel
    ex0 = ox + img_w + margin
    ey0 = oy
    ey1 = oy + min(img_h, 400)
    draw.rectangle([ex0, ey0, ex0 + elev_w, ey1], fill=(24, 27, 34, 255), outline=(70, 80, 95, 255), width=1)
    pts = debug_state["pts"]
    y_min_plot, y_max_plot = -0.8, max(4.2, debug_state["ceiling_h"] + 0.9)
    ybins = np.linspace(y_min_plot, y_max_plot, 90)
    yhist, yedges = np.histogram(pts[:, 1], bins=ybins)
    y_max_h = max(1, int(yhist.max()))

    def y_to_py(yv: float) -> float:
        frac = (yv - y_min_plot) / (y_max_plot - y_min_plot)
        return ey1 - frac * (ey1 - ey0)

    for i, cnt in enumerate(yhist):
        py_b = y_to_py(yedges[i])
        py_t = y_to_py(yedges[i + 1])
        bar_w = int((cnt / y_max_h) * (elev_w - 60))
        if bar_w > 0:
            draw.rectangle([ex0 + 45, py_t, ex0 + 45 + bar_w, py_b], fill=(110, 190, 240, 200))

    # Reference height lines
    for y_val, label, col_rgba in [
        (0.0, "Floor y=0.0m", (60, 255, 130, 255)),
        (debug_state["wall_y_min"], f"Slice min {debug_state['wall_y_min']:.2f}m", (255, 200, 70, 200)),
        (debug_state["wall_y_max"], f"Slice max {debug_state['wall_y_max']:.2f}m", (255, 200, 70, 200)),
        (debug_state["ceiling_h"], f"Ceiling y={debug_state['ceiling_h']:.2f}m", (90, 180, 255, 255)),
    ]:
        py = y_to_py(y_val)
        draw.line([(ex0 + 40, py), (ex0 + elev_w - 6, py)], fill=col_rgba, width=2)
        draw.text((ex0 + 48, py - 12), label, fill=col_rgba)

    # Header & Legend
    n_walls = sum(1 for c in colliders if c.category == "wall")
    n_obs = sum(1 for c in colliders if c.category == "obstacle")
    wt = "YES" if debug_state.get("watertight", False) else "NO"
    header = (
        f"{title} | Watertight={wt} | Floor=0m, Ceil={debug_state['ceiling_h']:.2f}m | "
        f"Walls={n_walls}, Obstacles={n_obs}, Spawn={spawn}"
    )
    draw.text((margin, 10), header, fill=(235, 240, 250, 255))

    os.makedirs(os.path.dirname(os.path.abspath(out_png)), exist_ok=True)
    canvas.save(out_png)
    print(f"[debug] saved overlay plot to {out_png}")


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------

def main() -> None:
    parser = argparse.ArgumentParser(description="Extract smoothed interior Unity colliders from 3DGS")
    parser.add_argument("input_file", help="Path to Unity-aligned .spz, .npz, or raw .ply")
    parser.add_argument("--out-json", required=True, help="Output .colliders.json path")
    parser.add_argument("--out-png", default=None, help="Optional debug visualization PNG path")
    parser.add_argument("--coord", default="rh_zup", help="Coordinate system if input is a raw .ply")
    parser.add_argument("--cell-size", type=float, default=0.08, help="2D occupancy grid cell size in meters")
    parser.add_argument("--wall-y-min", type=float, default=0.25, help="Lower Y of horizontal wall slice (m)")
    parser.add_argument("--wall-y-max", type=float, default=2.30, help="Upper Y of horizontal wall slice (m)")
    parser.add_argument("--max-walls", type=int, default=36, help="Maximum raw wall segments before merging")
    args = parser.parse_args()

    pos, opacity, scale_max = load_points(args.input_file, coord=args.coord)
    result, debug_state = extract_colliders(
        pos,
        opacity,
        scale_max,
        cell_size=args.cell_size,
        wall_y_min=args.wall_y_min,
        wall_y_max=args.wall_y_max,
        max_walls=args.max_walls,
    )

    os.makedirs(os.path.dirname(os.path.abspath(args.out_json)), exist_ok=True)
    with open(args.out_json, "w", encoding="utf-8") as f:
        json.dump(result, f, indent=2)
    print(f"[json] wrote {args.out_json}")

    if args.out_png:
        render_debug_png(debug_state, args.out_png, title=os.path.basename(args.input_file))


if __name__ == "__main__":
    main()
