"""Math equivalence & repaired-IL verification tests for Wave 10 Core combat CPU optimizations."""

import math
from pathlib import Path
import random
import re
import subprocess
import unittest

REPO = Path(__file__).resolve().parents[1]
WORK = REPO / "work"
REPAIRED_ACS = WORK / "recovered" / "il" / "Assembly-CSharp.dll"
ILDUMP = WORK / "recovered" / "bin" / "RecoveredRepairs" / "ILDump.exe"


# --- Pure-Python Unity-compatible Vector3 / Quaternion math helpers ---

def v_add(a, b):
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def v_sub(a, b):
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def v_scale(a, s):
    return (a[0] * s, a[1] * s, a[2] * s)


def v_dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def v_cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def v_len(a):
    return math.sqrt(v_dot(a, a))


def v_norm(a):
    l = v_len(a)
    if l < 1e-12:
        return (0.0, 0.0, 0.0)
    return (a[0] / l, a[1] / l, a[2] / l)


def v_ortho_normalize(normal, tangent):
    n = v_norm(normal)
    t = v_sub(tangent, v_scale(n, v_dot(tangent, n)))
    return n, v_norm(t)


def v_angle_deg(a, b):
    la = v_len(a)
    lb = v_len(b)
    if la < 1e-12 or lb < 1e-12:
        return 0.0
    d = max(-1.0, min(1.0, v_dot(a, b) / (la * lb)))
    return math.degrees(math.acos(d))


def q_norm(q):
    l = math.sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3])
    if l < 1e-12:
        return (0.0, 0.0, 0.0, 1.0)
    return (q[0] / l, q[1] / l, q[2] / l, q[3] / l)


def q_inv(q):
    # Unit quaternion inverse = conjugate.
    return (-q[0], -q[1], -q[2], q[3])


def q_mul(a, b):
    return q_norm((
        a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1],
        a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0],
        a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3],
        a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2],
    ))


def q_rot_vec(q, v):
    u = (q[0], q[1], q[2])
    s = q[3]
    uv = v_cross(u, v)
    uuv = v_cross(u, uv)
    return v_add(v, v_scale(v_add(v_scale(uv, s), uuv), 2.0))


def q_angle_axis(angle_deg, axis):
    ax = v_norm(axis)
    half = math.radians(angle_deg) * 0.5
    s = math.sin(half)
    c = math.cos(half)
    return q_norm((ax[0] * s, ax[1] * s, ax[2] * s, c))


def q_from_to(a, b):
    na = v_norm(a)
    nb = v_norm(b)
    d = max(-1.0, min(1.0, v_dot(na, nb)))
    if d > 0.999999:
        return (0.0, 0.0, 0.0, 1.0)
    if d < -0.999999:
        ortho = v_cross((1.0, 0.0, 0.0), na)
        if v_len(ortho) < 1e-6:
            ortho = v_cross((0.0, 1.0, 0.0), na)
        return q_angle_axis(180.0, ortho)
    c = v_cross(na, nb)
    return q_norm((c[0], c[1], c[2], 1.0 + d))


def q_lerp(a, b, t):
    d = a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3]
    if d < 0.0:
        b = (-b[0], -b[1], -b[2], -b[3])
    return q_norm((
        a[0] + (b[0] - a[0]) * t,
        a[1] + (b[1] - a[1]) * t,
        a[2] + (b[2] - a[2]) * t,
        a[3] + (b[3] - a[3]) * t,
    ))


def q_dot_abs(a, b):
    return abs(a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3])


def random_quat(rng):
    ax = (rng.uniform(-1, 1), rng.uniform(-1, 1), rng.uniform(-1, 1))
    return q_angle_axis(rng.uniform(-180, 180), ax)


def limit_angle_rotation(local_rot, default_local_rot, max_deg):
    """Simple swing-angle RotationLimit model matching RotationLimit.GetLimitedLocalRotation."""
    rel = q_mul(q_inv(default_local_rot), local_rot)
    w = max(-1.0, min(1.0, abs(rel[3])))
    ang = math.degrees(2.0 * math.acos(w))
    if ang <= max_deg or ang < 1e-6:
        return local_rot, False
    t = max_deg / ang
    clamped_rel = q_lerp((0.0, 0.0, 0.0, 1.0), rel, t)
    return q_mul(default_local_rot, clamped_rel), True


class SimTransform:
    """Reference hierarchical Transform tree with uniform positive scale."""

    def __init__(self, parent, local_pos, local_rot, scale=1.0):
        self.parent = parent
        self.local_pos = local_pos
        self.local_rot = q_norm(local_rot)
        self.scale = scale

    def world_scale(self):
        return self.scale * (self.parent.world_scale() if self.parent else 1.0)

    def world_rot(self):
        if self.parent is None:
            return self.local_rot
        return q_mul(self.parent.world_rot(), self.local_rot)

    def world_pos(self):
        if self.parent is None:
            return self.local_pos
        pr = self.parent.world_rot()
        ps = self.parent.world_scale()
        return v_add(self.parent.world_pos(), q_rot_vec(pr, v_scale(self.local_pos, ps)))

    def set_world_rot(self, wrot):
        if self.parent is None:
            self.local_rot = q_norm(wrot)
        else:
            self.local_rot = q_mul(q_inv(self.parent.world_rot()), wrot)


class CoreCombatOptMathTests(unittest.TestCase):
    def _build_chain(self, rng, n_bones, include_intermediate=True, root_scale=1.0):
        root = SimTransform(None, (rng.uniform(-5, 5), rng.uniform(-2, 2), rng.uniform(-5, 5)), random_quat(rng), root_scale)
        cur = root
        bones = []
        for i in range(n_bones):
            if include_intermediate and i > 0 and (i % 2 == 1):
                # Intermediate non-IK helper transform between bones[i-1] and bones[i].
                cur = SimTransform(cur, (rng.uniform(-0.1, 0.1), 0.15, rng.uniform(-0.1, 0.1)), random_quat(rng), 1.0)
            b = SimTransform(cur, (rng.uniform(-0.05, 0.05), rng.uniform(0.15, 0.35), rng.uniform(-0.05, 0.05)), random_quat(rng), 1.0)
            bones.append(b)
            cur = b
        # Aim transform is a descendant offset from the last bone (e.g. weapon barrel tip).
        aim_tf = SimTransform(cur, (0.04, 0.12, 0.35), random_quat(rng), 1.0)
        return root, bones, aim_tf

    def test_buffered_aim_ik_matches_stock_world_rotation_exactly(self):
        rng = random.Random(20261226)
        axis = (0.0, 0.0, 1.0)
        for trial in range(40):
            n = 6 if trial % 2 == 0 else 3
            root_scale = 0.5 if trial % 5 == 0 else 1.0
            _, stock_bones, stock_aim = self._build_chain(rng, n, include_intermediate=True, root_scale=root_scale)
            # Clone identical hierarchy for buffered solver.
            rng_state = rng.getstate()
            rng_clone = random.Random()
            rng_clone.setstate(rng_state)

            # Deep-copy hierarchy state identically.
            def clone_chain(aim_node, bone_nodes):
                nodes = []
                cur = aim_node
                while cur is not None:
                    nodes.append(cur)
                    cur = cur.parent
                nodes.reverse()
                mapping = {}
                for node in nodes:
                    p = mapping[node.parent] if node.parent is not None else None
                    mapping[node] = SimTransform(p, node.local_pos, node.local_rot, node.scale)
                return [mapping[b] for b in bone_nodes], mapping[aim_node]

            buf_bones, buf_aim = clone_chain(stock_aim, stock_bones)
            weights = [rng.uniform(0.3, 1.0) for _ in range(n)]
            defaults = [b.local_rot for b in stock_bones]
            limit_degs = [rng.uniform(15.0, 65.0) if (i % 2 == 0) else None for i in range(n)]

            ik_weight = rng.uniform(0.35, 1.0)
            pole_weight = rng.uniform(0.0, 0.6) if (trial % 3 == 0) else 0.0
            target_pos = (rng.uniform(-6, 6), rng.uniform(-2, 4), rng.uniform(-6, 6))
            pole_pos = (rng.uniform(-6, 6), rng.uniform(1, 5), rng.uniform(-6, 6))
            step = 1.0 / n
            max_iter = 4
            tol = 0.25

            # --- Stock per-iteration Transform.set_rotation() path ---
            for it in range(max_iter):
                if it >= 1 and v_angle_deg(q_rot_vec(stock_aim.world_rot(), axis), v_sub(target_pos, stock_aim.world_pos())) < tol:
                    break
                for k in range(n):
                    bw = (step * (k + 1) * ik_weight * weights[k]) if k < n - 1 else (ik_weight * weights[k])
                    if bw >= 0.0:
                        rot_off = q_from_to(q_rot_vec(stock_aim.world_rot(), axis), v_sub(target_pos, stock_aim.world_pos()))
                        stock_bones[k].set_world_rot(q_mul(q_lerp((0, 0, 0, 1), rot_off, bw), stock_bones[k].world_rot()))
                    if pole_weight > 0.0:
                        pole_dir = v_sub(pole_pos, stock_aim.world_pos())
                        normal = q_rot_vec(stock_aim.world_rot(), axis)
                        normal, pole_dir = v_ortho_normalize(normal, pole_dir)
                        to_pole = q_from_to(q_rot_vec(stock_aim.world_rot(), (0, 0, 1)), pole_dir)
                        stock_bones[k].set_world_rot(q_mul(q_lerp((0, 0, 0, 1), to_pole, bw * pole_weight), stock_bones[k].world_rot()))
                    if limit_degs[k] is not None:
                        lim, changed = limit_angle_rotation(stock_bones[k].local_rot, defaults[k], limit_degs[k])
                        if changed:
                            stock_bones[k].local_rot = lim

            # --- Buffered managed path (matching VitaScriptOpt.TryFastSolveIKSolverAim) ---
            b_pos = [b.world_pos() for b in buf_bones]
            b_rot = [b.world_rot() for b in buf_bones]
            b_lrot = [b.local_rot for b in buf_bones]
            b_prot = [q_mul(b_rot[i], q_inv(b_lrot[i])) for i in range(n)]
            aim_pos = buf_aim.world_pos()
            aim_rot = buf_aim.world_rot()

            for it in range(max_iter):
                if it >= 1 and v_angle_deg(q_rot_vec(aim_rot, axis), v_sub(target_pos, aim_pos)) < tol:
                    break
                for k in range(n):
                    bw = (step * (k + 1) * ik_weight * weights[k]) if k < n - 1 else (ik_weight * weights[k])
                    prev_w = b_rot[k]
                    pivot = b_pos[k]
                    net_delta = (0.0, 0.0, 0.0, 1.0)
                    if bw >= 0.0:
                        rot_off = q_from_to(q_rot_vec(aim_rot, axis), v_sub(target_pos, aim_pos))
                        d1 = q_lerp((0, 0, 0, 1), rot_off, bw)
                        b_rot[k] = q_mul(d1, b_rot[k])
                        aim_pos = v_add(pivot, q_rot_vec(d1, v_sub(aim_pos, pivot)))
                        aim_rot = q_mul(d1, aim_rot)
                        net_delta = d1
                    if pole_weight > 0.0:
                        pole_dir = v_sub(pole_pos, aim_pos)
                        normal = q_rot_vec(aim_rot, axis)
                        normal, pole_dir = v_ortho_normalize(normal, pole_dir)
                        to_pole = q_from_to(q_rot_vec(aim_rot, (0, 0, 1)), pole_dir)
                        d2 = q_lerp((0, 0, 0, 1), to_pole, bw * pole_weight)
                        b_rot[k] = q_mul(d2, b_rot[k])
                        aim_pos = v_add(pivot, q_rot_vec(d2, v_sub(aim_pos, pivot)))
                        aim_rot = q_mul(d2, aim_rot)
                        net_delta = q_mul(d2, net_delta)
                    lrot = q_mul(q_inv(b_prot[k]), b_rot[k])
                    if limit_degs[k] is not None:
                        lim, changed = limit_angle_rotation(lrot, defaults[k], limit_degs[k])
                        if changed:
                            lrot = lim
                            new_w = q_mul(b_prot[k], lrot)
                            cd = q_mul(new_w, q_inv(b_rot[k]))
                            b_rot[k] = new_w
                            aim_pos = v_add(pivot, q_rot_vec(cd, v_sub(aim_pos, pivot)))
                            aim_rot = q_mul(cd, aim_rot)
                            net_delta = q_mul(new_w, q_inv(prev_w))
                    b_lrot[k] = lrot
                    for m in range(k + 1, n):
                        b_pos[m] = v_add(pivot, q_rot_vec(net_delta, v_sub(b_pos[m], pivot)))
                        b_rot[m] = q_mul(net_delta, b_rot[m])
                        b_prot[m] = q_mul(net_delta, b_prot[m])

            for i in range(n):
                buf_bones[i].local_rot = b_lrot[i]

            for i in range(n):
                self.assertGreater(
                    q_dot_abs(stock_bones[i].local_rot, buf_bones[i].local_rot),
                    0.99999,
                    f"trial {trial} bone {i} localRot mismatch",
                )
            self.assertLess(v_len(v_sub(stock_aim.world_pos(), buf_aim.world_pos())), 1e-4)
            self.assertGreater(q_dot_abs(stock_aim.world_rot(), buf_aim.world_rot()), 0.99999)

    def test_buffered_ccd_ik_matches_stock_world_rotation_exactly(self):
        rng = random.Random(20261227)
        for trial in range(40):
            n = 4 if trial % 2 == 0 else 6
            _, stock_bones, stock_aim = self._build_chain(rng, n, include_intermediate=True, root_scale=1.0)

            def clone_chain(bone_nodes):
                nodes = []
                cur = bone_nodes[-1]
                while cur is not None:
                    nodes.append(cur)
                    cur = cur.parent
                nodes.reverse()
                mapping = {}
                for node in nodes:
                    p = mapping[node.parent] if node.parent is not None else None
                    mapping[node] = SimTransform(p, node.local_pos, node.local_rot, node.scale)
                return [mapping[b] for b in bone_nodes]

            buf_bones = clone_chain(stock_bones)
            weights = [rng.uniform(0.3, 1.0) for _ in range(n)]
            defaults = [b.local_rot for b in stock_bones]
            limit_degs = [rng.uniform(20.0, 75.0) if (i % 2 == 1) else None for i in range(n)]
            ik_weight = rng.uniform(0.4, 1.0)
            target_pos = (rng.uniform(-4, 4), rng.uniform(-1, 3), rng.uniform(-4, 4))
            max_iter = 4
            tol = 0.01

            # --- Stock CCD ---
            last_ld = (0.0, 0.0, 0.0)
            for it in range(max_iter):
                cur_ld = q_rot_vec(q_inv(stock_bones[0].world_rot()), v_sub(stock_bones[-1].world_pos(), stock_bones[0].world_pos()))
                if it >= 1 and v_len(v_sub(cur_ld, last_ld)) < tol:
                    break
                last_ld = cur_ld
                for j in range(n - 2, -1, -1):
                    to_last = v_sub(stock_bones[-1].world_pos(), stock_bones[j].world_pos())
                    to_tgt = v_sub(target_pos, stock_bones[j].world_pos())
                    trot = q_mul(q_from_to(to_last, to_tgt), stock_bones[j].world_rot())
                    w = weights[j] * ik_weight
                    if w >= 1.0:
                        stock_bones[j].set_world_rot(trot)
                    else:
                        stock_bones[j].set_world_rot(q_lerp(stock_bones[j].world_rot(), trot, w))
                    if limit_degs[j] is not None:
                        lim, changed = limit_angle_rotation(stock_bones[j].local_rot, defaults[j], limit_degs[j])
                        if changed:
                            stock_bones[j].local_rot = lim

            # --- Buffered CCD ---
            b_pos = [b.world_pos() for b in buf_bones]
            b_rot = [b.world_rot() for b in buf_bones]
            b_lrot = [b.local_rot for b in buf_bones]
            b_prot = [q_mul(b_rot[i], q_inv(b_lrot[i])) for i in range(n)]
            last_ld = (0.0, 0.0, 0.0)
            for it in range(max_iter):
                cur_ld = q_rot_vec(q_inv(b_rot[0]), v_sub(b_pos[-1], b_pos[0]))
                if it >= 1 and v_len(v_sub(cur_ld, last_ld)) < tol:
                    break
                last_ld = cur_ld
                for j in range(n - 2, -1, -1):
                    pivot = b_pos[j]
                    trot = q_mul(q_from_to(v_sub(b_pos[-1], pivot), v_sub(target_pos, pivot)), b_rot[j])
                    w = weights[j] * ik_weight
                    prev_w = b_rot[j]
                    new_w = trot if w >= 1.0 else q_lerp(prev_w, trot, w)
                    lrot = q_mul(q_inv(b_prot[j]), new_w)
                    if limit_degs[j] is not None:
                        lim, changed = limit_angle_rotation(lrot, defaults[j], limit_degs[j])
                        if changed:
                            lrot = lim
                            new_w = q_mul(b_prot[j], lrot)
                    dq = q_mul(new_w, q_inv(prev_w))
                    b_rot[j] = new_w
                    b_lrot[j] = lrot
                    for m in range(j + 1, n):
                        b_pos[m] = v_add(pivot, q_rot_vec(dq, v_sub(b_pos[m], pivot)))
                        b_rot[m] = q_mul(dq, b_rot[m])
                        b_prot[m] = q_mul(dq, b_prot[m])

            for i in range(n - 1):
                buf_bones[i].local_rot = b_lrot[i]

            for i in range(n):
                self.assertGreater(q_dot_abs(stock_bones[i].local_rot, buf_bones[i].local_rot), 0.99999)
                self.assertLess(v_len(v_sub(stock_bones[i].world_pos(), buf_bones[i].world_pos())), 1e-4)

    def test_bullet_local_rotation_spin_matches_world_rotate_around(self):
        rng = random.Random(20261228)
        for child_local_rot in (
            (0.0, 0.0, 0.0, 1.0),                      # Player Bullet
            (0.0, 0.7071068, 0.0, 0.7071068),          # EnemyBullet (pocisk_002, 90 deg Y)
        ):
            for _ in range(25):
                parent_rot = random_quat(rng)
                parent_pos = (rng.uniform(-20, 20), rng.uniform(-5, 5), rng.uniform(-20, 20))
                angle_deg = rng.uniform(-180.0, 180.0)

                parent = SimTransform(None, parent_pos, parent_rot, 1.0)
                stock_child = SimTransform(parent, (0.0, 0.0, 0.0), child_local_rot, 1.0)
                fast_child = SimTransform(parent, (0.0, 0.0, 0.0), child_local_rot, 1.0)

                # Stock: RotateAround(bullet.position, bullet.forward, angle)
                bullet_fwd = q_rot_vec(parent.world_rot(), (0.0, 0.0, 1.0))
                world_spin = q_angle_axis(angle_deg, bullet_fwd)
                stock_child.set_world_rot(q_mul(world_spin, stock_child.world_rot()))

                # Fast: localRotation = AngleAxis(angle, +Z) * localRotation
                half = math.radians(angle_deg) * 0.5
                local_spin = (0.0, 0.0, math.sin(half), math.cos(half))
                fast_child.local_rot = q_mul(local_spin, fast_child.local_rot)

                self.assertGreater(q_dot_abs(stock_child.world_rot(), fast_child.world_rot()), 0.999999)
                self.assertGreater(q_dot_abs(stock_child.local_rot, fast_child.local_rot), 0.999999)

    def test_fast_quat_and_slerp_match_reference(self):
        """Verify Wave 11 pure-C# Quaternion/Slerp formulas match reference math."""
        rng = random.Random(20261229)

        def fast_from_to(a, b):
            la2 = v_dot(a, a)
            lb2 = v_dot(b, b)
            if la2 < 1e-12 or lb2 < 1e-12:
                return (0.0, 0.0, 0.0, 1.0)
            na = v_scale(a, 1.0 / math.sqrt(la2))
            nb = v_scale(b, 1.0 / math.sqrt(lb2))
            d = v_dot(na, nb)
            if d >= 0.999999:
                return (0.0, 0.0, 0.0, 1.0)
            if d <= -0.999999:
                ax = v_cross((1.0, 0.0, 0.0), na)
                if v_dot(ax, ax) < 1e-6:
                    ax = v_cross((0.0, 1.0, 0.0), na)
                ax = v_norm(ax)
                return (ax[0], ax[1], ax[2], 0.0)
            c = v_cross(na, nb)
            return q_norm((c[0], c[1], c[2], 1.0 + d))

        def fast_slerp(a, b, t):
            t = max(0.0, min(1.0, t))
            la = v_len(a)
            lb = v_len(b)
            if la < 1e-6 or lb < 1e-6:
                return v_add(a, v_scale(v_sub(b, a), t))
            na = v_scale(a, 1.0 / la)
            nb = v_scale(b, 1.0 / lb)
            d = max(-1.0, min(1.0, v_dot(na, nb)))
            length = la + (lb - la) * t
            if d > 0.9995:
                dvec = v_norm(v_add(na, v_scale(v_sub(nb, na), t)))
                return v_scale(dvec, length)
            if d < -0.9995:
                ax = v_cross((0.0, 1.0, 0.0), na)
                if v_dot(ax, ax) < 1e-6:
                    ax = v_cross((1.0, 0.0, 0.0), na)
                ax = v_norm(ax)
                return v_scale(q_rot_vec(q_angle_axis(180.0 * t, ax), na), length)
            theta = math.acos(d)
            sin_t = math.sin(theta)
            s0 = math.sin((1.0 - t) * theta) / sin_t
            s1 = math.sin(t * theta) / sin_t
            return v_scale(v_add(v_scale(na, s0), v_scale(nb, s1)), length)

        # Edge cases: parallel, anti-parallel along all 3 axes, and random pairs.
        edge_pairs = [
            ((1.0, 0.0, 0.0), (1.0, 0.0, 0.0)),
            ((1.0, 0.0, 0.0), (-1.0, 0.0, 0.0)),
            ((0.0, 1.0, 0.0), (0.0, -1.0, 0.0)),
            ((0.0, 0.0, 1.0), (0.0, 0.0, -1.0)),
        ]
        for a, b in edge_pairs:
            q = fast_from_to(a, b)
            rot_a = q_rot_vec(q, v_norm(a))
            self.assertLess(v_len(v_sub(rot_a, v_norm(b))), 1e-5)

        for _ in range(100):
            a = (rng.uniform(-5, 5), rng.uniform(-5, 5), rng.uniform(-5, 5))
            b = (rng.uniform(-5, 5), rng.uniform(-5, 5), rng.uniform(-5, 5))
            q_ref = q_from_to(a, b)
            q_fast = fast_from_to(a, b)
            self.assertGreater(q_dot_abs(q_ref, q_fast), 0.999999)
            rot_a = q_rot_vec(q_fast, v_norm(a))
            self.assertLess(v_len(v_sub(rot_a, v_norm(b))), 1e-5)

            # Verify slerp endpoints and midpoint angle / length.
            s0 = fast_slerp(a, b, 0.0)
            s1 = fast_slerp(a, b, 1.0)
            sm = fast_slerp(a, b, 0.5)
            self.assertLess(v_len(v_sub(s0, a)), 1e-5)
            self.assertLess(v_len(v_sub(s1, b)), 1e-5)
            self.assertAlmostEqual(v_len(sm), 0.5 * (v_len(a) + v_len(b)), places=4)
            ang_ab = v_angle_deg(a, b)
            if 1.0 < ang_ab < 179.0:
                self.assertAlmostEqual(v_angle_deg(a, sm), 0.5 * ang_ab, places=3)
                self.assertAlmostEqual(v_angle_deg(sm, b), 0.5 * ang_ab, places=3)

    def test_rotated_aabb_segment_intersection_has_zero_false_negatives(self):
        """Verify Liang-Barsky rotated AABB broadphase never misses intersecting bullet segments."""
        rng = random.Random(20261230)

        def seg_intersects_aabb(p0, p1, bmin, bmax):
            tmin, tmax = 0.0, 1.0
            for k in range(3):
                d = p1[k] - p0[k]
                if abs(d) < 1e-7:
                    if p0[k] < bmin[k] or p0[k] > bmax[k]:
                        return False
                else:
                    inv = 1.0 / d
                    t1 = (bmin[k] - p0[k]) * inv
                    t2 = (bmax[k] - p0[k]) * inv
                    if t1 > t2:
                        t1, t2 = t2, t1
                    if t1 > tmin:
                        tmin = t1
                    if t2 < tmax:
                        tmax = t2
                    if tmin > tmax:
                        return False
            return True

        pad = 0.15
        rejected_near_misses = 0
        for _ in range(100):
            rot = random_quat(rng)
            pos = (rng.uniform(-10, 10), rng.uniform(-2, 5), rng.uniform(-10, 10))
            local_center = (rng.uniform(-0.2, 0.2), rng.uniform(0.0, 1.0), rng.uniform(-0.2, 0.2))
            half_ext = (rng.uniform(0.15, 0.45), rng.uniform(0.4, 1.0), rng.uniform(0.15, 0.45))

            ax = q_rot_vec(rot, (1.0, 0.0, 0.0))
            ay = q_rot_vec(rot, (0.0, 1.0, 0.0))
            az = q_rot_vec(rot, (0.0, 0.0, 1.0))
            wc = v_add(pos, q_rot_vec(rot, local_center))
            wx = abs(ax[0]) * half_ext[0] + abs(ay[0]) * half_ext[1] + abs(az[0]) * half_ext[2] + pad
            wy = abs(ax[1]) * half_ext[0] + abs(ay[1]) * half_ext[1] + abs(az[1]) * half_ext[2] + pad
            wz = abs(ax[2]) * half_ext[0] + abs(ay[2]) * half_ext[1] + abs(az[2]) * half_ext[2] + pad
            bmin = (wc[0] - wx, wc[1] - wy, wc[2] - wz)
            bmax = (wc[0] + wx, wc[1] + wy, wc[2] + wz)

            # Segment guaranteed to pass through an interior point of the oriented box.
            local_pt = (
                local_center[0] + rng.uniform(-half_ext[0], half_ext[0]),
                local_center[1] + rng.uniform(-half_ext[1], half_ext[1]),
                local_center[2] + rng.uniform(-half_ext[2], half_ext[2]),
            )
            hit_world = v_add(pos, q_rot_vec(rot, local_pt))
            ray_dir = v_norm((rng.uniform(-1, 1), rng.uniform(-1, 1), rng.uniform(-1, 1)))
            p0 = v_sub(hit_world, v_scale(ray_dir, rng.uniform(0.0, 2.0)))
            p1 = v_add(hit_world, v_scale(ray_dir, rng.uniform(0.0, 2.0)))
            self.assertTrue(seg_intersects_aabb(p0, p1, bmin, bmax))

            # Near-miss 2.0m outside the box (old 2.75m sphere would accept, tight AABB rejects).
            miss_start = (wc[0] + wx + 1.0, wc[1], wc[2] - 2.0)
            miss_end = (wc[0] + wx + 1.0, wc[1], wc[2] + 2.0)
            if not seg_intersects_aabb(miss_start, miss_end, bmin, bmax):
                rejected_near_misses += 1

        self.assertEqual(rejected_near_misses, 100)

    def test_wave11_review_followup_contracts(self):
        script_opt = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        postfx = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")

        # ApplyCrystalFocus must bail without caching when propId == 0 (before Start() runs).
        apply_body = script_opt.split("static void ApplyCrystalFocus(", 1)[1].split("public static void FastCrystalSetFocus(", 1)[0]
        self.assertIn("if (container == null || propId == 0)", apply_body)
        self.assertLess(apply_body.index("propId == 0"), apply_body.index("s_CrystalCache.TryGetValue"))

        # PruneWave11SceneCaches must reset s_CcPosFrame.
        prune_body = script_opt.split("static void PruneWave11SceneCaches()", 1)[1]
        self.assertIn("s_CcPosFrame = -1;", prune_body)

        # Core stage 3 12m look-at culls must depend on CoreAiOptActive(), not s_CoreCrowd/s_CorePoseBudget.
        look_ik = script_opt.split("public static bool ShouldSkipLookAtIK(", 1)[1].split("static bool IsDescendantOf(", 1)[0]
        self.assertIn("if (CoreAiOptActive() && sqrDist > 144f)", look_ik)
        self.assertNotIn("s_CoreCrowd", look_ik)
        target_upd = script_opt.split("public static void FastPejAiTargetUpdate(", 1)[1].split("if (!vita)", 1)[0]
        self.assertIn("if (CoreAiOptActive() && IsCrowdActive() && (self is PejAiLookAtTarget))", target_upd)
        self.assertNotIn("s_CoreCrowd", target_upd)

        # VitaPostFX.OnSceneUnloaded and idle SHGUI early returns must clear s_LastHsBarDrawn.
        unload_body = postfx.split("internal static void OnSceneUnloaded(", 1)[1].split("for (int i = s_BlitSHGUIs", 1)[0]
        self.assertIn("s_LastHsBarDrawn = false;", unload_body)
        self.assertIn("s_LastHsBarCells = -1;", unload_body)


class CoreCombatRepairedILTests(unittest.TestCase):
    def _dump(self, *filters, assembly=REPAIRED_ACS):
        if not assembly.is_file() or not ILDUMP.is_file():
            self.skipTest(f"Repaired {assembly.name} or ILDump.exe not present in work/")
        out = subprocess.check_output(
            [str(ILDUMP), str(assembly), *filters],
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        return out

    def test_core_pose_budget_uses_live_timeline_and_protects_attacks(self):
        compat = REPAIRED_ACS.with_name("SHCompat.dll")
        gate = self._dump("VitaScriptOpt::CoreFightActive()", assembly=compat)
        self.assertIn("LevelTimeline::Instance", gate)
        self.assertIn("isinst TowerTop3FlowControlVariant3", gate)
        self.assertIn("::get_isActiveAndEnabled()", gate)
        crowd = self._dump("VitaScriptOpt::EnsureCrowdSnapshot()", assembly=compat)
        self.assertIn("::CoreFightActive()", crowd)
        pose = self._dump("VitaScriptOpt::PrepareEnemyAnimatorLateUpdate(", assembly=compat)
        for attack in ("::ShotGraceUntil", "::get_MeleeDamage()", "::get_MeleeWeaponDamage()"):
            self.assertLess(pose.index(attack), pose.index("::CoreStride"))
        self.assertIn("::CoreOffscreen", pose)
        self.assertIn("::CorePhase", pose)
        self.assertIn("::AccumDt", pose)
        self.assertIn("UnityEngine.Animator::Update(System.Single)", pose)

    def test_core_ragdoll_budget_only_changes_interpolation_outside_replay(self):
        compat = REPAIRED_ACS.with_name("SHCompat.dll")
        update = self._dump("VitaScriptOpt::UpdateCoreBones(", assembly=compat)
        restore = self._dump("VitaScriptOpt::RestoreCoreBones(", assembly=compat)
        for guard in ("::CoreFightActive()", "::get_Playback()", "::get_IsRecording()"):
            self.assertLess(update.index(guard), update.index("::set_interpolation("))
        self.assertIn("::RestoreCoreBones(", update)
        for method in (update, restore):
            self.assertEqual(re.findall(r"UnityEngine\.Rigidbody::set_(\w+)", method), ["interpolation"])
            self.assertNotIn("UnityEngine.Collider::set_enabled", method)
            self.assertNotIn("::FreezeRagdollEntry(", method)
            self.assertNotIn("UnityEngine.Time::set_", method)

    def test_body_hierarchy_is_collected_once_after_head_replacement(self):
        for method, element in (("PejAiBody::Start()", "BodyPart"),
                                ("PejAiAnimator::ChangeLayerToDead()", "UnityEngine.Transform")):
            with self.subTest(method=method):
                il = self._dump(method)
                query = f"::GetComponentsInChildren<{element}>()"
                self.assertEqual(il.count(query), 1)
                store = re.search(re.escape(query) + r"\s+IL_\w+: stloc (V\d+)", il)
                self.assertIsNotNone(store)
                # Both the indexed access and the loop bound use that same array.
                self.assertEqual(len(re.findall(r"ldloc " + store[1] + r"\b", il)), 2)
                if element == "BodyPart":
                    self.assertLess(il.index("::ReplaceHead("), il.index(query))
                    for component in ("Collider", "Rigidbody"):
                        self.assertEqual(il.count(f"::GetComponents<UnityEngine.{component}>()"), 1)

    def test_repaired_apphotswitch_has_zero_float_boxing(self):
        il = self._dump("AppHotswitch::Update()")
        self.assertIn("== AppHotswitch::Update()", il)
        self.assertNotIn("box System.Single", il)
        self.assertNotIn("System.Object::Equals", il)

    def test_repaired_audiomanager_update_has_no_removeall_or_get_gameobject(self):
        il = self._dump("AudioManager::Update()")
        self.assertIn("PruneNullAudioSources", il)
        self.assertNotIn("::RemoveAll(", il)
        self.assertNotIn("Component::get_gameObject()", il)

    def test_repaired_bullet_update_uses_dedup_local_spin_and_dirty_reset(self):
        il = self._dump("Bullet::Update()", "Bullet::ConfigureBullet()", "Bullet::AvailablePickupEffectFadeOut()")
        self.assertIn("UpdateBulletAudioVolume", il)
        self.assertIn("FastRotateBulletMesh", il)
        self.assertNotIn("Transform::RotateAround", il)
        self.assertIn("__vitaLastTimeScale", il)
        self.assertIn("__vitaPickupEffectDirty", il)

    def test_repaired_camera_effects_uses_active_interpolator_list(self):
        il = self._dump(
            "Utilities.CameraEffects.CameraEffectsManager::Update()",
            "Utilities.CameraEffects.CameraEffectsInterpolator::set_State(",
        )
        self.assertIn("TickActiveCameraInterpolators", il)
        self.assertNotIn("CameraEffectsManager::interpolatorsList", il)
        self.assertIn("OnCameraEffectInterpolatorStateChanged", il)

    def test_repaired_finalik_uses_buffered_managed_solvers(self):
        il = self._dump(
            "RootMotion.FinalIK.IKSolverAim::OnUpdate()",
            "RootMotion.FinalIK.IKSolverCCD::OnUpdate()",
        )
        self.assertIn("TryFastSolveIKSolverAim", il)
        self.assertIn("TryFastSolveIKSolverCCD", il)

    def test_repaired_vita_enemy_combine_hooks_all_renderer_wrapper_and_body_paths(self):
        il = self._dump(
            "RendererWrapper::get_enabled()",
            "RendererWrapper::set_enabled(Boolean)",
            "RendererWrapper::Flush()",
            "PejAiBody::Update()",
            "PejAiBody::Stun(Vector3)",
            "PejAiBody::Kill(Collider,Bullet)",
            "PejAiBody::ReplaceHead(GameObject)",
            "PejAiBody::SetMaterial(Material)",
            "BodyMeshCutter::EnableBodyMeshCutting()",
            "BodyPartMeshCutter::RemoveBodyPart(",
            "BodyPartMeshCutter::HideOriginalMesh()",
            "BodyPartMeshCutter::set_IsArmored(Boolean)",
            "EnemySpawnEffect::SetupSpawnEffect(",
            "MaterialSwitchEffectManager::StartSwitchEffect()",
            "MaterialSwitchEffectManager::StopSwitchEffect()",
        )
        for expected in (
            "VitaEnemyCombine::IsWrapperSuppressed",
            "VitaEnemyCombine::OnWrapperSetEnabled",
            "RendererWrapper/OnEnableDelegate::Invoke()",
            "VitaEnemyCombine::OnWrapperFlushed",
            "VitaEnemyCombine::TickAndSyncPejAiBody",
            "VitaEnemyCombine::OnBodyStunned",
            "VitaEnemyCombine::UncombineBody",
            "VitaEnemyCombine::UncombineForCutter",
            "VitaEnemyCombine::UncombineForPart",
            "VitaEnemyCombine::UncombineForGameObject",
        ):
            self.assertIn(expected, il, f"Missing expected repaired IL call {expected}")

    def test_wave11_crystal_and_hotswitch_use_cached_helpers(self):
        il = self._dump(
            "ConcreteCrystalController::MakeCrystal()",
            "ConcreteCrystalController::MakeConcrete()",
            "ConcreteCrystalController::FocusHotswitch(Boolean)",
            "ConcreteCrystalController::Focus(Boolean)",
            "HotswitchableObject::Update()",
        )
        for expected in (
            "VitaScriptOpt::FastCrystalMakeCrystal",
            "VitaScriptOpt::FastCrystalMakeConcrete",
            "VitaScriptOpt::FastCrystalSetFocus",
            "VitaScriptOpt::FastHotswitchableObjectUpdate",
        ):
            self.assertIn(expected, il)
        self.assertNotIn("GetComponentsInChildren<UnityEngine.Renderer>", il)

    def test_wave11_setactive_dedup_and_player_spherecast_early_out(self):
        hide_il = self._dump("HideInPhotoMode::Update()")
        self.assertIn("VitaScriptOpt::SetActiveIfChanged", hide_il)
        self.assertNotIn("GameObject::SetActive(", hide_il)

        cross_il = self._dump("Crosshair2D::SetCrosshairType(")
        self.assertIn("VitaScriptOpt::SetActiveIfChanged", cross_il)
        self.assertNotIn("GameObject::SetActive(", cross_il)
        self.assertEqual(cross_il.count("Crosshair2D::GetCurrentCrosshair()"), 1)

        ground_il = self._dump("PlayerController::isRaycastGrounded()")
        self.assertIn("Physics::SphereCast(", ground_il)
        self.assertLess(
            ground_il.index("PlayerController::snapControllerToGround("),
            ground_il.index("Physics::SphereCast("),
        )

    def test_wave11_global_shader_and_pejai_and_shgui_and_audio_camera(self):
        gsvc_il = self._dump("GlobalShaderValueControl::updateAllTheTime()")
        self.assertIn("GlobalShaderValueControl::makeMeAnInstance()", gsvc_il)
        self.assertIn("VitaScriptOpt::FastGlobalShaderUpdateAllTheTime", gsvc_il)

        compat = REPAIRED_ACS.with_name("SHCompat.dll")
        gsvc_compat = self._dump("VitaScriptOpt::FastGlobalShaderUpdateAllTheTime(", assembly=compat)
        # Preserve UnityEngine.Random.Range(0, 1) call for replay determinism.
        self.assertIn("UnityEngine.Random::Range(System.Single,System.Single)", gsvc_compat)

        ai_il = self._dump(
            "PejAiController::GetGroundPosition(",
            "PejAiController::isWeaponInRightPosition()",
            "PejAiController::UpdateSpeed()",
            "PejAiController::UpdateMovement()",
            "PejAiController::DynamicCollisionWithPlayer()",
            "PejAiAnimator::LateUpdate()",
        )
        for expected in (
            "VitaScriptOpt::FastGetGroundPosition",
            "VitaScriptOpt::FastIsWeaponInRightPosition",
            "VitaScriptOpt::ShouldSkipDynamicCollisionWithPlayer",
        ):
            self.assertIn(expected, ai_il)

        spd_il = self._dump("PejAiController::UpdateSpeed()")
        self.assertEqual(spd_il.count("NavMeshAgent::get_velocity()"), 1)
        self.assertEqual(spd_il.count("Rigidbody::get_velocity()"), 1)

        mv_il = self._dump("PejAiController::UpdateMovement()")
        self.assertEqual(mv_il.count("Transform::get_forward()"), 1)

        late_il = self._dump("PejAiAnimator::LateUpdate()")
        # Spine is already a Transform; redundant Spine.get_transform() must be removed.
        self.assertIsNone(re.search(r"ldfld UnityEngine\.Transform PejAiAnimator::Spine\s+IL_\w+: callvirt .*Component::get_transform", late_il))
        # WeaponSocket block must be skipped on non-pose frames (V2 == false).
        self.assertLess(late_il.index("ldloc V2"), late_il.index("PejAiAnimator::currentWeaponSocket"))

        rng_il = self._dump(
            "StringScrambler::GetGlitchChar()",
            "SHGUIscramblebar::Redraw(",
            "SHGUIScrambHotswitch::RegenerateCarpet()",
        )
        self.assertIn("VitaScriptOpt::FastRandomRangeInt", rng_il)
        self.assertNotIn("UnityEngine.Random::Range(System.Int32,System.Int32)", rng_il)

        aud_il = self._dump("AudioManager::Update()")
        self.assertIn("VitaScriptOpt::TickAudioSourcePlaying", aud_il)

        cam_il = self._dump("Utilities.CameraEffects.CameraEffectsManager::Update()")
        self.assertIn("VitaScriptOpt::SyncCameraEffectsBoolPower", cam_il)
        self.assertNotIn("CustomMaterialOnScreen::HasEffectBoolPower", cam_il)

    def test_wave11_pure_csharp_ik_math_and_core_ai_toggles(self):
        compat = REPAIRED_ACS.with_name("SHCompat.dll")
        ik_il = self._dump(
            "VitaScriptOpt::TryFastSolveIKSolverAim(",
            "VitaScriptOpt::TryFastSolveIKSolverCCD(",
            "VitaScriptOpt::ComputeClampedAimPosition(",
            assembly=compat,
        )
        for forbidden in (
            "UnityEngine.Quaternion::Inverse(",
            "UnityEngine.Quaternion::FromToRotation(",
            "UnityEngine.Quaternion::Lerp(",
            "UnityEngine.Vector3::Slerp(",
        ):
            self.assertNotIn(forbidden, ik_il, f"Unexpected engine math icall {forbidden} in buffered IK")
        for expected in (
            "VitaScriptOpt::FastQuatInverse(",
            "VitaScriptOpt::FastQuatFromToRotation(",
            "VitaScriptOpt::FastQuatLerp",
            "VitaScriptOpt::FastVec3Slerp(",
        ):
            self.assertIn(expected, ik_il)

        cfg_il = self._dump("VitaScriptOpt::EnsureAnimConfigParsed()", assembly=compat)
        self.assertIn("SUPERHOT_VITA_CORE_AI", cfg_il)

        # Multi-frame raycast caches, alternate SHGUI PRNG, and distant LookAtTarget cull stay strictly gated to live Core stage 3.
        core_gate_il = self._dump(
            "VitaScriptOpt::FastGetGroundPosition(",
            "VitaScriptOpt::FastIsWeaponInRightPosition(",
            "VitaScriptOpt::FastRandomRangeInt(",
            "VitaScriptOpt::FastPejAiTargetUpdate(",
            assembly=compat,
        )
        self.assertEqual(core_gate_il.count("VitaScriptOpt::CoreAiOptActive()"), 4)
        core_helper_il = self._dump("VitaScriptOpt::CoreAiOptActive()", assembly=compat)
        self.assertIn("VitaScriptOpt::CoreFightActive()", core_helper_il)
        self.assertIn("SHReplays.SHReplaysManager::get_Playback()", core_helper_il)

        # FastCrystalMakeConcrete must clear focus without bouncing through FastCrystalMakeCrystal.
        make_concrete_il = self._dump("VitaScriptOpt::FastCrystalMakeConcrete(", assembly=compat)
        self.assertNotIn("VitaScriptOpt::FastCrystalMakeCrystal", make_concrete_il)
        self.assertIn("VitaScriptOpt::ApplyCrystalFocus", make_concrete_il)
        self.assertIn("stfld System.Boolean ConcreteCrystalController::IsCrystal", make_concrete_il)

        shgui_il = self._dump(
            "VitaPostFX::ShouldSkipIdleSHGUIUpdate(",
            "VitaPostFX::IsHsBarThrottleEnabled()",
            assembly=compat,
        )
        self.assertIn("IsHsBarThrottleEnabled()", shgui_il)
        self.assertIn("SUPERHOT_VITA_SHGUI_BAR_THROTTLE", shgui_il)


if __name__ == "__main__":
    unittest.main()
