// MIT License — Copyright (c) 2026 xob0t
//
// Self-contained, deterministic Garland-Heckbert QEM half-edge-collapse mesh
// simplifier for in-place Unity index-buffer decimation.
//
// Key invariants:
// - Vertices are NEVER created or modified: every output triangle index is one
//   of the original input vertex indices, so m_VertexData and .resS stay 100%
//   untouched.
// - Coincident spatial vertices (split by normals/UVs) are welded topologically
//   for QEM edge collapse while each surviving triangle remaps to the best
//   attribute-compatible original vertex index at the target spatial position.
// - Protects open borders during edge collapse. Checks for damage from tiny
//   UV1 islands and retries with strict UV1 and normal constraints. On dense
//   backed relief, the retry can omit shallow sides unless borders are locked.
// - Fully deterministic: no unordered_map iteration or floating-point races;
//   priority-queue ties break by (from_sp, to_sp).

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <queue>
#include <vector>

#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#endif

namespace {

constexpr uint32_t kMagic = 0x4D455152u;  // "RQEM"
constexpr uint32_t kVersion = 1u;

constexpr uint32_t kFlagHasNormal = 1u << 0;
constexpr uint32_t kFlagHasUV0 = 1u << 1;
constexpr uint32_t kFlagHasUV1 = 1u << 2;
constexpr uint32_t kFlagLockBorder = 1u << 3;
constexpr uint32_t kFlagWorldSpace = 1u << 4;

struct Vec3 {
    double x = 0.0, y = 0.0, z = 0.0;
};

struct Vec2 {
    double x = 0.0, y = 0.0;
};

inline Vec3 operator+(const Vec3& a, const Vec3& b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline Vec3 operator-(const Vec3& a, const Vec3& b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline Vec3 operator*(const Vec3& a, double s) { return {a.x * s, a.y * s, a.z * s}; }

inline double dot(const Vec3& a, const Vec3& b) { return a.x * b.x + a.y * b.y + a.z * b.z; }

inline Vec3 cross(const Vec3& a, const Vec3& b) {
    return {
        a.y * b.z - a.z * b.y,
        a.z * b.x - a.x * b.z,
        a.x * b.y - a.y * b.x,
    };
}

inline double length_sq(const Vec3& a) { return dot(a, a); }
inline double length(const Vec3& a) { return std::sqrt(length_sq(a)); }

inline double dist_sq(const Vec2& a, const Vec2& b) {
    double dx = a.x - b.x;
    double dy = a.y - b.y;
    return dx * dx + dy * dy;
}

// Symmetric 4x4 Garland-Heckbert quadric matrix stored as 10 upper-triangular doubles.
struct Quadric {
    double m[10] = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0};

    void add_plane(double a, double b, double c, double d, double weight) {
        m[0] += weight * a * a;
        m[1] += weight * a * b;
        m[2] += weight * a * c;
        m[3] += weight * a * d;
        m[4] += weight * b * b;
        m[5] += weight * b * c;
        m[6] += weight * b * d;
        m[7] += weight * c * c;
        m[8] += weight * c * d;
        m[9] += weight * d * d;
    }

    Quadric operator+(const Quadric& o) const {
        Quadric r;
        for (int i = 0; i < 10; ++i) r.m[i] = m[i] + o.m[i];
        return r;
    }

    Quadric& operator+=(const Quadric& o) {
        for (int i = 0; i < 10; ++i) m[i] += o.m[i];
        return *this;
    }

    double eval(const Vec3& p) const {
        const double x = p.x, y = p.y, z = p.z;
        return m[0] * x * x + 2.0 * m[1] * x * y + 2.0 * m[2] * x * z + 2.0 * m[3] * x +
               m[4] * y * y + 2.0 * m[5] * y * z + 2.0 * m[6] * y +
               m[7] * z * z + 2.0 * m[8] * z + m[9];
    }
};

struct DisjointSet {
    std::vector<uint32_t> parent;

    explicit DisjointSet(size_t n) : parent(n) {
        for (size_t i = 0; i < n; ++i) parent[i] = static_cast<uint32_t>(i);
    }

    uint32_t find(uint32_t x) {
        while (parent[x] != x) {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    void unite(uint32_t a, uint32_t b) {
        a = find(a);
        b = find(b);
        if (a == b) return;
        if (a > b) std::swap(a, b);
        parent[b] = a;
    }
};

struct Tri {
    uint32_t v[3];   // original compact vertex indices
    uint32_t sp[3];  // spatial vertex indices
    Vec3 normal;
    bool alive = true;
};

struct HeapEntry {
    double cost;
    uint32_t a;
    uint32_t b;
    uint32_t gen_a;
    uint32_t gen_b;

    // Min-heap ordering via std::priority_queue (invert comparison).
    bool operator>(const HeapEntry& o) const {
        if (cost != o.cost) return cost > o.cost;
        if (a != o.a) return a > o.a;
        return b > o.b;
    }
};

bool read_exact(FILE* f, void* dst, size_t nbytes) {
    return nbytes == 0 || std::fread(dst, 1, nbytes, f) == nbytes;
}

bool write_exact(FILE* f, const void* src, size_t nbytes) {
    return nbytes == 0 || std::fwrite(src, 1, nbytes, f) == nbytes;
}

struct SubmeshInput {
    uint32_t num_verts = 0;
    uint32_t num_tris = 0;
    uint32_t target_tris = 0;
    uint32_t flags = 0;
    float max_error = 0.02f;
    std::vector<float> pos;
    std::vector<float> nrm;
    std::vector<float> uv0;
    std::vector<float> uv1;
    std::vector<uint32_t> tris;
};

struct SubmeshOutput {
    std::vector<uint32_t> indices;
    float max_err_used = 0.0f;
};

// A small, shallow open shell over a solid panel can be represented by its
// front faces. The area vector cancels for closed shells and points away
// from the opening for raised details. Baked vertices use Unity metres. For
// local meshes use fractions of the model diagonal and require a denser set.
using Face = std::array<uint32_t, 3>;

static void simplify_relief(const std::vector<Face>& source, std::vector<Tri>& triangles,
                            const std::vector<Vec3>& points, double scale, uint32_t target,
                            bool world_space) {
    // Points have already been normalized. Limit local relief to 1/128 of
    // the diagonal, independent of the import units or instance transform.
    if (!world_space) scale = 128 * 0.05;
    struct Shell {
        Vec3 area_vector;
        double area = 0;
        std::vector<Tri*> faces;
    };
    DisjointSet components(points.size());
    for (const Face& f : source) {
        components.unite(f[0], f[1]);
        components.unite(f[1], f[2]);
    }
    std::vector<uint32_t> slot(points.size(), UINT32_MAX);
    std::vector<Shell> shells;
    double source_area = 0;
    for (const Face& f : source) {
        uint32_t& id = slot[components.find(f[0])];
        if (id == UINT32_MAX) {
            id = static_cast<uint32_t>(shells.size());
            shells.emplace_back();
        }
        Shell& s = shells[id];
        Vec3 p = points[f[0]];
        Vec3 a = cross(points[f[1]] - p, points[f[2]] - p) * (0.5 * scale * scale);
        s.area_vector = s.area_vector + a;
        double area = length(a);
        s.area += area;
        source_area += area;
    }
    auto area_of = [&](const Tri& t) {
        Vec3 p = points[t.sp[0]];
        return 0.5 * scale * scale *
               length(cross(points[t.sp[1]] - p, points[t.sp[2]] - p));
    };
    double remaining_area = 0;
    size_t remaining_faces = 0;
    std::vector<const Tri*> panels;
    for (Tri& t : triangles) {
        if (!t.alive) continue;
        Shell& s = shells[slot[components.find(t.sp[0])]];
        remaining_area += area_of(t);
        ++remaining_faces;
        if (s.area > 0.25) panels.push_back(&t);
        // A strip of vents can be one shallow shell spanning several bays.
        // Keep panel and detail sets disjoint so a strip cannot back itself.
        if (s.area <= 0.25) s.faces.push_back(&t);
    }
    if (panels.empty() || remaining_faces <= target) return;
    // Bound work even on meshes with many unrelated shells. Keeping all
    // the detail is safe when the search would be too expensive.
    if (panels.size() > 4000000 / shells.size()) return;
    unsigned details = 0;
    std::vector<Tri*> sides;
    for (const Shell& s : shells) {
        if (s.faces.size() <= 2) continue;
        double projected = length(s.area_vector);
        if (projected <= 0 || projected < 0.25 * s.area) continue;
        Vec3 axis = s.area_vector * (1 / projected);
        Vec3 lo{1, 1, 1}, hi{};
        double back = 2, front = -2;
        unsigned keep = 0;
        for (const Tri* t : s.faces) {
            if (dot(t->normal, axis) > 0.25) ++keep;
            for (uint32_t i : t->sp) {
                const Vec3& p = points[i];
                lo = {std::min(lo.x, p.x), std::min(lo.y, p.y), std::min(lo.z, p.z)};
                hi = {std::max(hi.x, p.x), std::max(hi.y, p.y), std::max(hi.z, p.z)};
                front = std::max(front, dot(p, axis));
                back = std::min(back, dot(p, axis));
            }
        }
        if (keep < 2 || keep == s.faces.size() || (front - back) * scale > 0.05) continue;
        // Test the surviving geometry, not an original panel that QEM removed.
        Vec3 center = (lo + hi) * 0.5;
        Vec3 start = center + axis * (front - dot(center, axis));
        bool backed = false;
        for (const Tri* t : panels) {
            if (dot(t->normal, axis) < 0.7) continue;
            Vec3 p = points[t->sp[0]];
            Vec3 e1 = points[t->sp[1]] - p, e2 = points[t->sp[2]] - p;
            Vec3 h = cross(e2, axis);
            double det = dot(e1, h);
            if (det <= 1e-14) continue;
            Vec3 d = start - p;
            double u = dot(d, h);
            double eps = 1e-9 * det;
            if (u < -eps || u > det + eps) continue;
            Vec3 q = cross(d, e1);
            double v = -dot(q, axis);
            if (v < -eps || u + v > det + eps) continue;
            double depth = scale * dot(q, e2) / det;
            if (depth >= 0 && depth <= 0.05 && depth <= (front - back) * scale + 0.01) {
                backed = true;
                break;
            }
        }
        if (backed) {
            ++details;
            for (Tri* t : s.faces)
                if (dot(t->normal, axis) <= 0.25) sides.push_back(t);
        }
    }
    // Only dense repeated detailing justifies losing side shading at grazing
    // angles. Leave individual handles, ladder rungs and small groups intact.
    if (details < (world_space ? 16u : 64u) || remaining_faces - sides.size() < target) return;
    for (Tri* t : sides) remaining_area -= area_of(*t);
    if (remaining_area < 0.80 * source_area) return;
    for (Tri* t : sides) t->alive = false;
}

// Count faces whose geometric normal disagrees with at least one authored
// corner. Compare rates to the source so deliberate smooth shading is allowed.
struct NormalDamage {
    uint32_t faces = 0, oblique = 0, backwards = 0;

    void add(const Tri& tr, const std::vector<Vec3>& normals) {
        double alignment = 1.0;
        for (auto v : tr.v) alignment = std::min(alignment, dot(tr.normal, normals[v]));
        ++faces;
        if (alignment < 0.7) ++oblique;
        if (alignment < -0.2) ++backwards;
    }

    bool severe_since(const NormalDamage& source, uint32_t mixed, bool shared_atlas) const {
        if (!faces || !source.faces) return false;
        // An additional quarter of the faces off by >45 degrees, including
        // at least one in twenty facing away, indicates systematic damage.
        const uint64_t denom = uint64_t(faces) * source.faces;
        auto increased = [&](uint64_t now, uint64_t before, unsigned divisor) {
            uint64_t a = now * source.faces, b = before * faces;
            return a > b && a - b >= denom / divisor + (denom % divisor != 0);
        };
        if (10ULL * mixed >= faces && increased(oblique, source.oblique, 4) &&
            increased(backwards, source.backwards, 20)) return true;
        // A shared mesh with a full UV atlas can retain many more triangles
        // than its static-batched copy. Hundreds of inverted corners can then
        // hide below the severe percentage cutoffs. Require dense damage on
        // all three signals and a substantial number of backwards faces.
        return shared_atlas && backwards >= 64 && 20ULL * mixed >= faces &&
               increased(oblique, source.oblique, 10) && increased(backwards, source.backwards, 50);
    }
};

SubmeshOutput decimate_submesh(const SubmeshInput& in, bool protect_faces, bool& retry) {
    retry = false;
    SubmeshOutput out;
    const uint32_t nv = in.num_verts;
    const uint32_t nt = in.num_tris;
    if (nv == 0 || nt == 0) return out;

    const bool has_nrm = (in.flags & kFlagHasNormal) != 0;
    const bool has_uv0 = (in.flags & kFlagHasUV0) != 0;
    const bool has_uv1 = (in.flags & kFlagHasUV1) != 0;
    const bool lock_border = (in.flags & kFlagLockBorder) != 0;

    // 1. Load positions and normalize to [0, 1] by bounding-box diagonal.
    Vec3 bmin{std::numeric_limits<double>::infinity(),
              std::numeric_limits<double>::infinity(),
              std::numeric_limits<double>::infinity()};
    Vec3 bmax{-std::numeric_limits<double>::infinity(),
              -std::numeric_limits<double>::infinity(),
              -std::numeric_limits<double>::infinity()};

    std::vector<Vec3> vpos(nv);
    for (uint32_t i = 0; i < nv; ++i) {
        double x = in.pos[i * 3 + 0];
        double y = in.pos[i * 3 + 1];
        double z = in.pos[i * 3 + 2];
        vpos[i] = {x, y, z};
        bmin.x = std::min(bmin.x, x);
        bmin.y = std::min(bmin.y, y);
        bmin.z = std::min(bmin.z, z);
        bmax.x = std::max(bmax.x, x);
        bmax.y = std::max(bmax.y, y);
        bmax.z = std::max(bmax.z, z);
    }

    double diag = length(bmax - bmin);
    double inv_scale = (diag > 1e-8) ? (1.0 / diag) : 1.0;
    for (uint32_t i = 0; i < nv; ++i) {
        vpos[i] = (vpos[i] - bmin) * inv_scale;
    }

    std::vector<Vec3> vnrm;
    if (has_nrm) {
        vnrm.resize(nv);
        for (uint32_t i = 0; i < nv; ++i) {
            Vec3 n{in.nrm[i * 3 + 0], in.nrm[i * 3 + 1], in.nrm[i * 3 + 2]};
            double l = length(n);
            vnrm[i] = (l > 1e-8) ? (n * (1.0 / l)) : Vec3{0, 0, 0};
        }
    }

    std::vector<Vec2> vuv0, vuv1;
    if (has_uv0) {
        vuv0.resize(nv);
        for (uint32_t i = 0; i < nv; ++i) vuv0[i] = {in.uv0[i * 2 + 0], in.uv0[i * 2 + 1]};
    }
    if (has_uv1) {
        vuv1.resize(nv);
        for (uint32_t i = 0; i < nv; ++i) vuv1[i] = {in.uv1[i * 2 + 0], in.uv1[i * 2 + 1]};
    }

    // 2. Deterministic spatial welding (quantized normalized coords to 1e-5).
    struct QKey {
        int64_t x, y, z;
        uint32_t v;
        bool operator<(const QKey& o) const {
            if (x != o.x) return x < o.x;
            if (y != o.y) return y < o.y;
            if (z != o.z) return z < o.z;
            return v < o.v;
        }
    };
    std::vector<QKey> qkeys(nv);
    for (uint32_t i = 0; i < nv; ++i) {
        qkeys[i] = {
            static_cast<int64_t>(std::llround(vpos[i].x * 1e5)),
            static_cast<int64_t>(std::llround(vpos[i].y * 1e5)),
            static_cast<int64_t>(std::llround(vpos[i].z * 1e5)),
            i,
        };
    }
    std::sort(qkeys.begin(), qkeys.end());

    std::vector<uint32_t> vert_to_sp(nv, 0);
    std::vector<Vec3> sp_pos;
    std::vector<std::vector<uint32_t>> sp_verts;
    sp_pos.reserve(nv);
    sp_verts.reserve(nv);

    for (uint32_t i = 0; i < nv; ) {
        uint32_t j = i + 1;
        while (j < nv && qkeys[j].x == qkeys[i].x && qkeys[j].y == qkeys[i].y && qkeys[j].z == qkeys[i].z) {
            ++j;
        }
        uint32_t sp_id = static_cast<uint32_t>(sp_pos.size());
        Vec3 avg{0, 0, 0};
        std::vector<uint32_t> group;
        group.reserve(j - i);
        for (uint32_t k = i; k < j; ++k) {
            uint32_t vi = qkeys[k].v;
            vert_to_sp[vi] = sp_id;
            group.push_back(vi);
            avg = avg + vpos[vi];
        }
        sp_pos.push_back(avg * (1.0 / static_cast<double>(j - i)));
        sp_verts.push_back(std::move(group));
        i = j;
    }
    const uint32_t num_sp = static_cast<uint32_t>(sp_pos.size());

    // 3. Build active triangles, dropping degenerate ones.
    std::vector<Tri> tris;
    tris.reserve(nt);
    for (uint32_t t = 0; t < nt; ++t) {
        uint32_t i0 = in.tris[t * 3 + 0];
        uint32_t i1 = in.tris[t * 3 + 1];
        uint32_t i2 = in.tris[t * 3 + 2];
        if (i0 >= nv || i1 >= nv || i2 >= nv) continue;
        if (i0 == i1 || i1 == i2 || i2 == i0) continue;
        uint32_t s0 = vert_to_sp[i0];
        uint32_t s1 = vert_to_sp[i1];
        uint32_t s2 = vert_to_sp[i2];
        if (s0 == s1 || s1 == s2 || s2 == s0) continue;
        Vec3 fn = cross(sp_pos[s1] - sp_pos[s0], sp_pos[s2] - sp_pos[s0]);
        double fl = length(fn);
        if (fl <= 1e-14) continue;
        Tri tr;
        tr.v[0] = i0;
        tr.v[1] = i1;
        tr.v[2] = i2;
        tr.sp[0] = s0;
        tr.sp[1] = s1;
        tr.sp[2] = s2;
        tr.normal = fn * (1.0 / fl);
        tr.alive = true;
        tris.push_back(tr);
    }

    uint32_t active_tris = static_cast<uint32_t>(tris.size());
    if (active_tris <= in.target_tris) {
        out.indices.reserve(active_tris * 3);
        for (const Tri& tr : tris) {
            out.indices.push_back(tr.v[0]);
            out.indices.push_back(tr.v[1]);
            out.indices.push_back(tr.v[2]);
        }
        return out;
    }

    std::vector<Face> source;
    if (protect_faces && !lock_border) {
        source.reserve(tris.size());
        for (const Tri& t : tris) source.push_back({t.sp[0], t.sp[1], t.sp[2]});
    }
    NormalDamage source_damage;
    if (has_uv1 && has_nrm && !protect_faces) {
        for (const Tri& tr : tris) source_damage.add(tr, vnrm);
    }

    // 4. Compute connected UV1 lightmap charts (and optionally UV0 charts).
    double uv1_span = 0.0;
    std::vector<uint32_t> uv1_chart(nv, 0);
    std::vector<uint8_t> is_micro_uv1_chart(nv, 0);
    if (has_uv1) {
        double umin = std::numeric_limits<double>::infinity();
        double umax = -std::numeric_limits<double>::infinity();
        double vmin = std::numeric_limits<double>::infinity();
        double vmax = -std::numeric_limits<double>::infinity();
        for (uint32_t i = 0; i < nv; ++i) {
            umin = std::min(umin, vuv1[i].x);
            umax = std::max(umax, vuv1[i].x);
            vmin = std::min(vmin, vuv1[i].y);
            vmax = std::max(vmax, vuv1[i].y);
        }
        uv1_span = std::max(umax - umin, vmax - vmin);

        DisjointSet ds(nv);
        for (const Tri& tr : tris) {
            ds.unite(tr.v[0], tr.v[1]);
            ds.unite(tr.v[1], tr.v[2]);
        }
        for (uint32_t sp = 0; sp < num_sp; ++sp) {
            const auto& gv = sp_verts[sp];
            for (size_t a = 0; a < gv.size(); ++a) {
                for (size_t b = a + 1; b < gv.size(); ++b) {
                    if (dist_sq(vuv1[gv[a]], vuv1[gv[b]]) < 1e-6) {
                        ds.unite(gv[a], gv[b]);
                    }
                }
            }
        }
        std::vector<double> c_umin(nv, std::numeric_limits<double>::infinity());
        std::vector<double> c_umax(nv, -std::numeric_limits<double>::infinity());
        std::vector<double> c_vmin(nv, std::numeric_limits<double>::infinity());
        std::vector<double> c_vmax(nv, -std::numeric_limits<double>::infinity());
        for (uint32_t i = 0; i < nv; ++i) {
            uint32_t c = ds.find(i);
            uv1_chart[i] = c;
            c_umin[c] = std::min(c_umin[c], vuv1[i].x);
            c_umax[c] = std::max(c_umax[c], vuv1[i].x);
            c_vmin[c] = std::min(c_vmin[c], vuv1[i].y);
            c_vmax[c] = std::max(c_vmax[c], vuv1[i].y);
        }
        // Micro-charts (<= 4% of lightmap atlas span, e.g. sub-pixel bevel strips on dense
        // mechanical props like server racks and consoles) may bridge to adjacent local UV1
        // charts on the same prop, while large architectural charts stay strictly locked.
        for (uint32_t i = 0; i < nv; ++i) {
            uint32_t c = uv1_chart[i];
            if (c == i && c_umax[c] >= c_umin[c]) {
                double cspan = std::max(c_umax[c] - c_umin[c], c_vmax[c] - c_vmin[c]);
                if (cspan <= 0.04) {
                    is_micro_uv1_chart[c] = 1;
                }
            }
        }
    }
    // The budget pass permits local shortcuts in a small atlas patch. The
    // protected pass always respects chart boundaries.
    const bool compact_uv1 = has_uv1 && (uv1_span <= 0.06);

    // 5. Build spatial edge list for border/non-manifold/crease/seam analysis.
    struct EdgeRec {
        uint32_t sa, sb;
        uint32_t tri_idx;
        uint32_t va, vb;  // original vertex indices corresponding to sa, sb in tri_idx
        bool operator<(const EdgeRec& o) const {
            if (sa != o.sa) return sa < o.sa;
            if (sb != o.sb) return sb < o.sb;
            return tri_idx < o.tri_idx;
        }
    };
    std::vector<EdgeRec> edges;
    edges.reserve(tris.size() * 3);
    for (uint32_t ti = 0; ti < tris.size(); ++ti) {
        const Tri& tr = tris[ti];
        for (int e = 0; e < 3; ++e) {
            int e2 = (e + 1) % 3;
            uint32_t sa = tr.sp[e], sb = tr.sp[e2];
            uint32_t va = tr.v[e], vb = tr.v[e2];
            if (sa > sb) {
                std::swap(sa, sb);
                std::swap(va, vb);
            }
            edges.push_back({sa, sb, ti, va, vb});
        }
    }
    std::sort(edges.begin(), edges.end());

    // Detect UV0 fragmentation fraction across manifold spatial edges.
    uint64_t manifold_edge_cnt = 0;
    uint64_t uv0_split_cnt = 0;
    if (has_uv0) {
        for (size_t i = 0; i < edges.size(); ) {
            size_t j = i + 1;
            while (j < edges.size() && edges[j].sa == edges[i].sa && edges[j].sb == edges[i].sb) ++j;
            if (j - i == 2) {
                ++manifold_edge_cnt;
                if (dist_sq(vuv0[edges[i].va], vuv0[edges[i + 1].va]) > 1e-6 ||
                    dist_sq(vuv0[edges[i].vb], vuv0[edges[i + 1].vb]) > 1e-6) {
                    ++uv0_split_cnt;
                }
            }
            i = j;
        }
    }
    const bool enforce_uv0_seams =
        has_uv0 && manifold_edge_cnt > 0 &&
        (static_cast<double>(uv0_split_cnt) / static_cast<double>(manifold_edge_cnt) < 0.35);

    std::vector<uint32_t> uv0_chart(nv, 0);
    if (enforce_uv0_seams) {
        DisjointSet ds(nv);
        for (const Tri& tr : tris) {
            ds.unite(tr.v[0], tr.v[1]);
            ds.unite(tr.v[1], tr.v[2]);
        }
        for (uint32_t sp = 0; sp < num_sp; ++sp) {
            const auto& gv = sp_verts[sp];
            for (size_t a = 0; a < gv.size(); ++a) {
                for (size_t b = a + 1; b < gv.size(); ++b) {
                    if (dist_sq(vuv0[gv[a]], vuv0[gv[b]]) < 1e-6) {
                        ds.unite(gv[a], gv[b]);
                    }
                }
            }
        }
        for (uint32_t i = 0; i < nv; ++i) uv0_chart[i] = ds.find(i);
    }

    // 6. Initialize per-spatial-vertex quadrics, areas, incidence lists, and border/seam flags.
    std::vector<Quadric> Q_geom(num_sp);
    std::vector<Quadric> Q_wall(num_sp);
    std::vector<Quadric> Q_border(num_sp);
    std::vector<double> area_sum(num_sp, 0.0);
    std::vector<double> wall_weight(num_sp, 0.0);
    std::vector<double> border_weight(num_sp, 0.0);
    std::vector<uint8_t> is_border(num_sp, 0);
    std::vector<uint8_t> is_nonmanifold(num_sp, 0);
    std::vector<uint8_t> has_split_nrm(num_sp, 0);
    if (has_nrm) {
        for (uint32_t sp = 0; sp < num_sp; ++sp) {
            const auto& gv = sp_verts[sp];
            for (size_t i = 0; i < gv.size() && !has_split_nrm[sp]; ++i) {
                for (size_t j = i + 1; j < gv.size(); ++j) {
                    if (dot(vnrm[gv[i]], vnrm[gv[j]]) < 0.707) {
                        has_split_nrm[sp] = 1;
                        break;
                    }
                }
            }
        }
    }
    std::vector<std::vector<uint32_t>> sp_tris(num_sp);

    for (uint32_t ti = 0; ti < tris.size(); ++ti) {
        const Tri& tr = tris[ti];
        const Vec3& p0 = sp_pos[tr.sp[0]];
        const Vec3& p1 = sp_pos[tr.sp[1]];
        const Vec3& p2 = sp_pos[tr.sp[2]];
        double area = 0.5 * length(cross(p1 - p0, p2 - p0));
        double d = -dot(tr.normal, p0);
        for (int k = 0; k < 3; ++k) {
            uint32_t sp = tr.sp[k];
            Q_geom[sp].add_plane(tr.normal.x, tr.normal.y, tr.normal.z, d, area);
            area_sum[sp] += area;
            sp_tris[sp].push_back(ti);
        }
    }

    auto add_edge_wall = [&](std::vector<Quadric>& Q_dst, std::vector<double>& w_dst,
                             uint32_t sa, uint32_t sb, const Vec3& fn, double weight) {
        Vec3 evec = sp_pos[sb] - sp_pos[sa];
        double elen_sq = length_sq(evec);
        if (elen_sq <= 1e-16) return;
        Vec3 bn = cross(evec, fn);
        double bl = length(bn);
        if (bl <= 1e-14) return;
        bn = bn * (1.0 / bl);
        double bd = -dot(bn, sp_pos[sa]);
        double w = weight * elen_sq;
        Q_dst[sa].add_plane(bn.x, bn.y, bn.z, bd, w);
        Q_dst[sb].add_plane(bn.x, bn.y, bn.z, bd, w);
        w_dst[sa] += w;
        w_dst[sb] += w;
    };

    std::vector<std::pair<uint32_t, uint32_t>> unique_edges;
    unique_edges.reserve(edges.size() / 2);

    for (size_t i = 0; i < edges.size(); ) {
        size_t j = i + 1;
        while (j < edges.size() && edges[j].sa == edges[i].sa && edges[j].sb == edges[i].sb) ++j;
        uint32_t sa = edges[i].sa;
        uint32_t sb = edges[i].sb;
        size_t cnt = j - i;
        unique_edges.push_back({sa, sb});

        if (cnt == 1) {
            is_border[sa] = 1;
            is_border[sb] = 1;
            add_edge_wall(Q_border, border_weight, sa, sb, tris[edges[i].tri_idx].normal, 1.0);
        } else if (cnt > 2) {
            is_nonmanifold[sa] = 1;
            is_nonmanifold[sb] = 1;
        } else {
            // cnt == 2 manifold edge: check UV1 seam, sharp crease, UV0 seam.
            const EdgeRec& e0 = edges[i];
            const EdgeRec& e1 = edges[i + 1];
            const Vec3& fn0 = tris[e0.tri_idx].normal;
            const Vec3& fn1 = tris[e1.tri_idx].normal;
            Vec3 avg_fn = fn0 + fn1;
            double afl = length(avg_fn);
            Vec3 wall_fn = (afl > 1e-8) ? (avg_fn * (1.0 / afl)) : fn0;

            if (has_uv1 && (dist_sq(vuv1[e0.va], vuv1[e1.va]) > 1e-6 ||
                            dist_sq(vuv1[e0.vb], vuv1[e1.vb]) > 1e-6)) {
                const bool micro_edge =
                    compact_uv1 ||
                    is_micro_uv1_chart[uv1_chart[e0.va]] || is_micro_uv1_chart[uv1_chart[e1.va]] ||
                    is_micro_uv1_chart[uv1_chart[e0.vb]] || is_micro_uv1_chart[uv1_chart[e1.vb]];
                add_edge_wall(Q_wall, wall_weight, sa, sb, wall_fn, micro_edge && !protect_faces ? 0.5 : 4.0);
            }
            if (dot(fn0, fn1) < 0.707) {
                add_edge_wall(Q_wall, wall_weight, sa, sb, wall_fn, 2.0);
            }
            if (enforce_uv0_seams && (dist_sq(vuv0[e0.va], vuv0[e1.va]) > 1e-6 ||
                                      dist_sq(vuv0[e0.vb], vuv0[e1.vb]) > 1e-6)) {
                add_edge_wall(Q_wall, wall_weight, sa, sb, wall_fn, 2.0);
            }
        }
        i = j;
    }

    // 7. Helper to evaluate a half-edge collapse `a -> b`.
    std::vector<uint8_t> sp_alive(num_sp, 1);
    std::vector<uint32_t> sp_gen(num_sp, 0);

    // Scratch buffers reused across evaluations to avoid heap churn.
    std::vector<uint32_t> neighbor_stamp(num_sp, 0);
    uint32_t stamp = 0;
    std::vector<std::pair<uint32_t, uint32_t>> remap_plan;  // (tri_idx, new_vi_at_b)

    const double max_err_sq = static_cast<double>(in.max_error) * static_cast<double>(in.max_error);

    auto find_best_vert_at_b = [&](uint32_t vi_a, uint32_t sp_a, uint32_t sp_b,
                                   double tri_uv1_len_sq, double tri_uv0_len_sq,
                                   double geom_err_sq,
                                   double& out_attr_pen) -> uint32_t {
        const auto& cand = sp_verts[sp_b];
        uint32_t best_v = UINT32_MAX;
        double best_score = std::numeric_limits<double>::infinity();
        double best_pen = 0.0;

        const double uv1_limit_sq = std::max(0.03 * 0.03, 16.0 * tri_uv1_len_sq);
        const double uv0_limit_sq = std::max(0.08 * 0.08, 16.0 * tri_uv0_len_sq);
        // Micro-chart cross-chart collapses target sub-centimeter bevels only (<= 0.55x max_error)
        // so real structural slats/shelves (e.g. 4cm server rack bays) stay razor-sharp.
        const double micro_err_limit_sq = (0.55 * static_cast<double>(in.max_error)) *
                                          (0.55 * static_cast<double>(in.max_error));

        for (uint32_t vi_b : cand) {
            double score = 0.0;
            double pen = 0.0;

            if (has_uv1) {
                const bool same_chart = (uv1_chart[vi_b] == uv1_chart[vi_a]);
                const bool micro_a = is_micro_uv1_chart[uv1_chart[vi_a]] != 0;
                if (!same_chart) {
                    if (protect_faces) continue;
                    if (!compact_uv1) {
                        if (!micro_a || geom_err_sq > micro_err_limit_sq) continue;
                    }
                }
                double d1 = dist_sq(vuv1[vi_b], vuv1[vi_a]);
                const double limit_sq = (!same_chart && micro_a)
                    ? std::max(uv1_limit_sq, 0.08 * 0.08)
                    : uv1_limit_sq;
                if (d1 > limit_sq) continue;
                score += 1000.0 * d1 + (same_chart ? 0.0 : 25.0);
                pen += (same_chart ? 1e-3 : 5e-3) * d1;
            }

            if (has_nrm) {
                double nd = dot(vnrm[vi_b], vnrm[vi_a]);
                double ndiff = 1.0 - std::min(1.0, nd);
                double w_nrm = has_split_nrm[sp_a] ? 5e-5 : 1e-5;
                score += 10.0 * ndiff;
                pen += w_nrm * ndiff * ndiff;
            }

            if (enforce_uv0_seams) {
                if (uv0_chart[vi_b] != uv0_chart[vi_a]) continue;
                double d0 = dist_sq(vuv0[vi_b], vuv0[vi_a]);
                if (d0 > uv0_limit_sq) continue;
                score += 50.0 * d0;
                pen += 1e-4 * d0;
            } else if (has_uv0) {
                double d0 = dist_sq(vuv0[vi_b], vuv0[vi_a]);
                score += 0.5 * d0;
            }

            if (score < best_score || (score == best_score && vi_b < best_v)) {
                best_score = score;
                best_v = vi_b;
                best_pen = pen;
            }
        }
        out_attr_pen = best_pen;
        return best_v;
    };

    auto eval_collapse = [&](uint32_t a, uint32_t b, bool fill_plan, double& out_cost, double& out_geom_err_sq) -> bool {
        if (a == b || !sp_alive[a] || !sp_alive[b]) return false;
        if (is_nonmanifold[a]) return false;
        double border_pen = 0.0;
        if (is_border[a]) {
            if (lock_border || !is_border[b]) return false;
            // Allow border-to-border collapse ONLY when strictly collinear (preserves corners!).
            double berr = std::max(0.0, (Q_border[a] + Q_border[b]).eval(sp_pos[b]));
            double bw = std::max(border_weight[a] + border_weight[b], 1e-12);
            double berr_sq = berr / bw;
            if (berr_sq > 1e-6) return false;
            border_pen = 10.0 * berr_sq;
        }

        // True 3D geometric QEM error check (fast early reject!).
        Quadric qab = Q_geom[a] + Q_geom[b];
        double qerr = std::max(0.0, qab.eval(sp_pos[b]));
        double asum = std::max(area_sum[a] + area_sum[b], 1e-12);
        double geom_err_sq = qerr / asum;
        if (geom_err_sq > max_err_sq) return false;

        double wall_pen = 0.0;
        double ww = wall_weight[a] + wall_weight[b];
        if (ww > 1e-12) {
            double werr = std::max(0.0, (Q_wall[a] + Q_wall[b]).eval(sp_pos[b]));
            wall_pen = 0.5 * (werr / ww);
        }

        // The only legal shared neighbors are the opposite corners of the
        // edge's incident faces. Stamp a's ring, exempt those corners, then
        // probe it directly from b. No sorting or clearing per candidate.
        if (++stamp == 0) {
            std::fill(neighbor_stamp.begin(), neighbor_stamp.end(), 0);
            ++stamp;
        }
        uint32_t opposite[2];
        unsigned count = 0;
        for (uint32_t ti : sp_tris[a]) {
            const Tri& tr = tris[ti];
            if (!tr.alive) continue;
            bool has_b = false;
            uint32_t third = UINT32_MAX;
            for (uint32_t s : tr.sp) {
                if (s == b) has_b = true;
                else if (s != a) {
                    neighbor_stamp[s] = stamp;
                    third = s;
                }
            }
            if (has_b && third != UINT32_MAX) {
                if (count == 2) return false;
                opposite[count++] = third;
            }
        }
        if (!count) return false;
        for (unsigned i = 0; i < count; ++i) neighbor_stamp[opposite[i]] = 0;
        for (uint32_t ti : sp_tris[b]) {
            const Tri& tr = tris[ti];
            if (!tr.alive) continue;
            for (uint32_t s : tr.sp)
                if (neighbor_stamp[s] == stamp) return false;
        }

        // Check triangle flips & attribute remapping for all surviving triangles incident to a.
        if (fill_plan) remap_plan.clear();
        double max_attr_pen = 0.0;

        for (uint32_t ti : sp_tris[a]) {
            const Tri& tr = tris[ti];
            if (!tr.alive) continue;
            if (tr.sp[0] == b || tr.sp[1] == b || tr.sp[2] == b) continue;

            int ka = -1;
            for (int k = 0; k < 3; ++k) {
                if (tr.sp[k] == a) {
                    ka = k;
                    break;
                }
            }
            if (ka < 0) continue;

            int k1 = (ka + 1) % 3;
            int k2 = (ka + 2) % 3;
            Vec3 new_n = cross(sp_pos[tr.sp[k1]] - sp_pos[b], sp_pos[tr.sp[k2]] - sp_pos[b]);
            double nl = length(new_n);
            if (nl <= 1e-14) return false;
            new_n = new_n * (1.0 / nl);
            if (dot(new_n, tr.normal) < 0.25) return false;

            double tri_uv1_len_sq = 0.0;
            if (has_uv1) {
                tri_uv1_len_sq = std::max({
                    dist_sq(vuv1[tr.v[0]], vuv1[tr.v[1]]),
                    dist_sq(vuv1[tr.v[1]], vuv1[tr.v[2]]),
                    dist_sq(vuv1[tr.v[2]], vuv1[tr.v[0]]),
                });
            }
            double tri_uv0_len_sq = 0.0;
            if (enforce_uv0_seams) {
                tri_uv0_len_sq = std::max({
                    dist_sq(vuv0[tr.v[0]], vuv0[tr.v[1]]),
                    dist_sq(vuv0[tr.v[1]], vuv0[tr.v[2]]),
                    dist_sq(vuv0[tr.v[2]], vuv0[tr.v[0]]),
                });
            }

            double pen = 0.0;
            uint32_t best_vb = find_best_vert_at_b(tr.v[ka], a, b, tri_uv1_len_sq, tri_uv0_len_sq, geom_err_sq, pen);
            if (best_vb == UINT32_MAX) return false;
            // Small sequential rotations can turn a shelf into a diagonal
            // even if each step passed the incremental flip test.
            if (protect_faces && has_nrm && (dot(new_n, vnrm[best_vb]) < 0.7 ||
                                  dot(new_n, vnrm[tr.v[k1]]) < 0.7 ||
                                  dot(new_n, vnrm[tr.v[k2]]) < 0.7)) return false;
            if (best_vb == tr.v[k1] || best_vb == tr.v[k2]) return false;
            max_attr_pen = std::max(max_attr_pen, pen);
            if (fill_plan) remap_plan.push_back({ti, best_vb});
        }

        out_geom_err_sq = geom_err_sq;
        out_cost = geom_err_sq + wall_pen + border_pen + max_attr_pen;
        return true;
    };

    // 8. Populate deterministic min-heap with all directed half-edges.
    std::priority_queue<HeapEntry, std::vector<HeapEntry>, std::greater<HeapEntry>> pq;
    for (const auto& [sa, sb] : unique_edges) {
        double cost = 0.0, gerr = 0.0;
        if (eval_collapse(sa, sb, false, cost, gerr)) {
            pq.push({cost, sa, sb, 0, 0});
        }
        if (eval_collapse(sb, sa, false, cost, gerr)) {
            pq.push({cost, sb, sa, 0, 0});
        }
    }

    // 9. Main QEM half-edge collapse loop.
    double max_geom_err_sq_used = 0.0;
    std::vector<uint32_t> affected_nb;

    while (active_tris > in.target_tris && !pq.empty()) {
        HeapEntry top = pq.top();
        pq.pop();

        uint32_t a = top.a;
        uint32_t b = top.b;
        if (!sp_alive[a] || !sp_alive[b]) continue;
        if (sp_gen[a] != top.gen_a || sp_gen[b] != top.gen_b) continue;

        double cost = 0.0, gerr_sq = 0.0;
        if (!eval_collapse(a, b, true, cost, gerr_sq)) continue;

        // If cost increased significantly due to neighbor updates, push updated cost back.
        if (cost > top.cost * 1.0001 + 1e-12) {
            pq.push({cost, a, b, sp_gen[a], sp_gen[b]});
            continue;
        }

        // Commit collapse `a -> b`.
        max_geom_err_sq_used = std::max(max_geom_err_sq_used, gerr_sq);
        sp_alive[a] = 0;
        Q_geom[b] += Q_geom[a];
        Q_wall[b] += Q_wall[a];
        Q_border[b] += Q_border[a];
        area_sum[b] += area_sum[a];
        wall_weight[b] += wall_weight[a];
        border_weight[b] += border_weight[a];
        is_border[b] |= is_border[a];

        // Kill triangles containing both a and b.
        for (uint32_t ti : sp_tris[a]) {
            Tri& tr = tris[ti];
            if (!tr.alive) continue;
            if (tr.sp[0] == b || tr.sp[1] == b || tr.sp[2] == b) {
                tr.alive = false;
                --active_tris;
            }
        }

        // Remap surviving triangles incident to a -> b using exact prevalidated plan.
        for (const auto& [ti, new_vb] : remap_plan) {
            Tri& tr = tris[ti];
            if (!tr.alive) continue;
            for (int k = 0; k < 3; ++k) {
                if (tr.sp[k] == a) {
                    tr.sp[k] = b;
                    tr.v[k] = new_vb;
                }
            }
            Vec3 fn = cross(sp_pos[tr.sp[1]] - sp_pos[tr.sp[0]], sp_pos[tr.sp[2]] - sp_pos[tr.sp[0]]);
            double fl = length(fn);
            if (fl <= 1e-14) {
                tr.alive = false;
                --active_tris;
                continue;
            }
            tr.normal = fn * (1.0 / fl);
            sp_tris[b].push_back(ti);
        }
        sp_tris[a].clear();

        // Compact dead triangles from sp_tris[b] and gather 1-ring neighbors of b.
        affected_nb.clear();
        size_t w = 0;
        for (uint32_t ti : sp_tris[b]) {
            const Tri& tr = tris[ti];
            if (!tr.alive) continue;
            sp_tris[b][w++] = ti;
            for (int k = 0; k < 3; ++k) {
                if (tr.sp[k] != b) affected_nb.push_back(tr.sp[k]);
            }
        }
        sp_tris[b].resize(w);

        std::sort(affected_nb.begin(), affected_nb.end());
        affected_nb.erase(std::unique(affected_nb.begin(), affected_nb.end()), affected_nb.end());

        // Bump generation for b and push updated incident half-edges.
        ++sp_gen[b];
        for (uint32_t nb : affected_nb) {
            if (!sp_alive[nb]) continue;
            double c1 = 0.0, g1 = 0.0;
            if (eval_collapse(b, nb, false, c1, g1)) {
                pq.push({c1, b, nb, sp_gen[b], sp_gen[nb]});
            }
            double c2 = 0.0, g2 = 0.0;
            if (eval_collapse(nb, b, false, c2, g2)) {
                pq.push({c2, nb, b, sp_gen[nb], sp_gen[b]});
            }
        }
    }

    if (!source.empty())
        simplify_relief(source, tris, sp_pos, diag, in.target_tris, in.flags & kFlagWorldSpace);

    // 10. Emit surviving triangles in deterministic order.
    NormalDamage damage;
    uint32_t mixed = 0;
    out.indices.reserve(active_tris * 3);
    for (const Tri& tr : tris) {
        if (!tr.alive) continue;
        if (tr.v[0] == tr.v[1] || tr.v[1] == tr.v[2] || tr.v[2] == tr.v[0]) continue;
        if (has_uv1 && has_nrm && !protect_faces) {
            damage.add(tr, vnrm);
            if (uv1_chart[tr.v[0]] != uv1_chart[tr.v[1]] ||
                uv1_chart[tr.v[1]] != uv1_chart[tr.v[2]]) ++mixed;
        }
        out.indices.push_back(tr.v[0]);
        out.indices.push_back(tr.v[1]);
        out.indices.push_back(tr.v[2]);
    }
    // Only pay for another pass when remapping crosses many chart
    // boundaries as well. Smooth curved props do not need this repair.
    retry = damage.severe_since(source_damage, mixed, !compact_uv1 && !(in.flags & kFlagWorldSpace));
    out.max_err_used = static_cast<float>(std::sqrt(max_geom_err_sq_used));
    return out;
}

}  // namespace

int main(int argc, char** argv) {
    FILE* in_file = stdin;
    FILE* out_file = stdout;
    if (argc == 3) {
        in_file = std::fopen(argv[1], "rb");
        if (!in_file) {
            std::fprintf(stderr, "qem_decimate: cannot open input %s\n", argv[1]);
            return 2;
        }
        out_file = std::fopen(argv[2], "wb");
        if (!out_file) {
            std::fclose(in_file);
            std::fprintf(stderr, "qem_decimate: cannot open output %s\n", argv[2]);
            return 3;
        }
    } else if (argc != 1) {
        std::fprintf(stderr, "usage: qem_decimate [<in.rqem> <out.rqem>]\n");
        return 2;
    } else {
#ifdef _WIN32
        _setmode(_fileno(stdin), _O_BINARY);
        _setmode(_fileno(stdout), _O_BINARY);
#endif
    }

    int exit_code = 0;
    while (true) {
        uint32_t hdr[6];
        size_t got = std::fread(hdr, sizeof(uint32_t), 6, in_file);
        if (got == 0) break;  // clean EOF
        if (got != 6 || hdr[0] != kMagic || hdr[1] != kVersion) {
            std::fprintf(stderr, "qem_decimate: invalid header (got=%zu magic=0x%x ver=%u)\n",
                         got, hdr[0], hdr[1]);
            exit_code = 2;
            break;
        }
        SubmeshInput in;
        in.num_verts = hdr[2];
        in.num_tris = hdr[3];
        in.target_tris = hdr[4];
        in.flags = hdr[5];
        if (!read_exact(in_file, &in.max_error, sizeof(float))) {
            std::fprintf(stderr, "qem_decimate: truncated max_error\n");
            exit_code = 2;
            break;
        }

        in.pos.resize(static_cast<size_t>(in.num_verts) * 3);
        if (!read_exact(in_file, in.pos.data(), in.pos.size() * sizeof(float))) { exit_code = 2; break; }

        if (in.flags & kFlagHasNormal) {
            in.nrm.resize(static_cast<size_t>(in.num_verts) * 3);
            if (!read_exact(in_file, in.nrm.data(), in.nrm.size() * sizeof(float))) { exit_code = 2; break; }
        }
        if (in.flags & kFlagHasUV0) {
            in.uv0.resize(static_cast<size_t>(in.num_verts) * 2);
            if (!read_exact(in_file, in.uv0.data(), in.uv0.size() * sizeof(float))) { exit_code = 2; break; }
        }
        if (in.flags & kFlagHasUV1) {
            in.uv1.resize(static_cast<size_t>(in.num_verts) * 2);
            if (!read_exact(in_file, in.uv1.data(), in.uv1.size() * sizeof(float))) { exit_code = 2; break; }
        }

        in.tris.resize(static_cast<size_t>(in.num_tris) * 3);
        if (!read_exact(in_file, in.tris.data(), in.tris.size() * sizeof(uint32_t))) { exit_code = 2; break; }

        bool retry = false;
        SubmeshOutput out = decimate_submesh(in, false, retry);
        // Re-run from the untouched source, keeping even tiny UV islands
        // separate. Release the first pass's scratch buffers before retrying.
        if (retry) {
            out = {};
            out = decimate_submesh(in, true, retry);
        }
        uint32_t out_hdr[2] = {kMagic, static_cast<uint32_t>(out.indices.size() / 3)};
        if (!write_exact(out_file, out_hdr, sizeof(out_hdr)) ||
            !write_exact(out_file, &out.max_err_used, sizeof(float)) ||
            !write_exact(out_file, out.indices.data(), out.indices.size() * sizeof(uint32_t))) {
            std::fprintf(stderr, "qem_decimate: write failed\n");
            exit_code = 3;
            break;
        }
        std::fflush(out_file);
    }
    if (argc == 3) {
        if (std::fclose(out_file) != 0 && exit_code == 0) exit_code = 3;
        std::fclose(in_file);
    }
    return exit_code;
}
