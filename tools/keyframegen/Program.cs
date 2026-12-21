// Console tool that bakes the clew rope keyframes of the sailboat rotatesail animation.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

// Offline generator. It bakes the aim-and-stretch solve of the clew rope rig into keyframes for the
// "rotatesail" shape animation. It uses the real VintagestoryAPI.dll primitives (Mat4f, Quaternionf,
// ShapeElement), so its result matches how the engine poses the model.
//
// The mast, spar and sail swing and the billow are hand-authored in the model tool (see starting-point.json,
// the checked-in export). This tool solves only the clew ropes, because the authoring tool cannot track a
// fixed hull anchor through the swing. The clew rope of each branch is one rigid chain under the ClewOrigin
// of that branch (ClewORIGIN, ClewORIGINFurled or ClewRopeOrigin). Only the root of the chain gets a
// keyframe (rotation and stretchY). Each segment below it, the terminal knot included, is a plain [0,16,0]
// translation, so it follows the root through the composed transform. CLAUDE.md ("Clew ropes") holds the
// design history.
//
// Usage: dotnet run -- [input shape.json] [output keyframes.json]
// The defaults are starting-point.json for the input and clewkeyframes.json for the output.
//
// GetLocalTransformMatrix does not reset its `output` matrix to identity. It multiplies Translate, Rotate
// and Scale onto the current contents. Every call below therefore resets its scratch matrix with
// Mat4f.Identity() first.

#region Shape loading

string shapePath = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "starting-point.json");
string outPath = args.Length > 1 ? args[1] : "clewkeyframes.json";

string json = File.ReadAllText(shapePath);
Shape shape = JsonConvert.DeserializeObject<Shape>(json)!;

var byName = new Dictionary<string, ShapeElement>(StringComparer.OrdinalIgnoreCase);
void Walk(ShapeElement[]? elements, ShapeElement? parent)
{
    if (elements == null) return;
    foreach (ShapeElement e in elements)
    {
        e.ParentElement = parent;
        if (e.Name != null) byName[e.Name] = e;
        Walk(e.Children, e);
    }
}
Walk(shape.Elements, null);

ShapeElement Find(string name) =>
    byName.TryGetValue(name, out ShapeElement? e) ? e : throw new Exception($"element not found: {name}");

const string RotatorName = "MastORIGIN";
const string OriginName = "ORIGIN";
const string AnchorR = "ClewKnotAnchorR";
const string AnchorL = "ClewKnotAnchorL";

#endregion

#region Branch definitions

// The names match the shape (see starting-point.json). Keep them in sync if the export changes.
// StbdPulley/PortPulley need only a reciprocal-scale keyframe (see Solve). Every other element between
// the root and the pulley or knot is a pure [0,16,0] translation with no pose, so it needs no keyframe.
//
// The frame-0/89/179 offset of each SailRoot (pixel units, like From/RotationOrigin) is hand-authored in
// the "rotatesail" animation of boat-sailed-animations.json. This tool does not solve it. The sail roots
// pivot about their own rotationOrigin, not the mast axis, so the keyframes carry a small correcting
// translation of up to 4 px. The solve chain must apply the same translation at every densified frame, with
// the same frame-fraction lerp that the engine applies. Frame0Offset and Frame179Offset below must match
// the SailX keyframes in boat-sailed-animations.json. CLAUDE.md ("Clew ropes") explains the failure that
// a missing offset causes.
Branch[] branches =
{
    new("SailFurled",   "ClewORIGINFurled", "ClewRopeR5", "ClewRopeL5", "Block11", "BlockL4",
        Frame0Offset: new float[] { 2f, 0f, -2f }, Frame179Offset: new float[] { 2f, 0f, 2f }),
    new("SailHalf",     "ClewRopeOrigin",   "RClew1",     "LClew1",     "Block4",  "BlockL2",
        Frame0Offset: new float[] { -4f, 0f, 0f }, Frame179Offset: new float[] { 0.6f, 0f, -4f }),
    new("SailUnfurled", "ClewORIGIN",       "ClewRopeR1", "ClewRopeL1", "Block1",  "BlockL",
        Frame0Offset: new float[] { -3f, 0f, 0f }, Frame179Offset: new float[] { 1.1f, 0f, -4f }),
};

#endregion

#region Matrix helpers

float[] Sixteenths(double[]? v) => v == null ? new float[3] : new[] { (float)v[0] / 16f, (float)v[1] / 16f, (float)v[2] / 16f };

// Round-trip ("R") formatting writes an exact integer without a decimal point (for example "0" instead of
// "0.0"). The shape JSON always writes floats with a decimal point, so Fmt adds ".0" in that case.
string Fmt(float v)
{
    string s = v.ToString("R");
    return s.Contains('.') || s.Contains('E') || s.Contains('e') ? s : s + ".0";
}

float Dot(float[] m, int row, float[] v) => m[row] * v[0] + m[4 + row] * v[1] + m[8 + row] * v[2];

bool Normalize(float[] v)
{
    double len = Math.Sqrt((double)v[0] * v[0] + (double)v[1] * v[1] + (double)v[2] * v[2]);
    if (len < 1e-9) return false;
    v[0] = (float)(v[0] / len); v[1] = (float)(v[1] / len); v[2] = (float)(v[2] / len);
    return true;
}

// Recovers Rx*Ry*Rz angles in degrees from a rotation matrix. If cos(degY) != 0, the decomposition has two
// valid solutions: the one below, and degY' = 180-degY, degX' = degX+180, degZ' = degZ+180 (all wrapped to
// +-180). Both compose to the same matrix. A fixed choice can put adjacent frames on opposite solutions for
// a smooth rotation, which reads as a sign-flip bounce at runtime. `prev` is the decomposition of the
// previous frame for the same element, or null for the first frame of a walk. The method picks the
// solution closer to `prev`, so a continuous rotation bakes to a continuous Euler triple.
void ToEulerXYZ(float[] m, (float x, float y, float z)? prev, out float degX, out float degY, out float degZ)
{
    float ay = (float)Math.Asin(GameMath.Clamp(m[8], -1f, 1f)) * GameMath.RAD2DEG;
    float ax = (float)Math.Atan2(-m[9], m[10]) * GameMath.RAD2DEG;
    float az = (float)Math.Atan2(-m[4], m[0]) * GameMath.RAD2DEG;

    if (prev == null) { degX = ax; degY = ay; degZ = az; return; }

    float bx = GameMath.AngleDegDistance(0f, ax + 180f);
    float by = GameMath.AngleDegDistance(0f, 180f - ay);
    float bz = GameMath.AngleDegDistance(0f, az + 180f);

    float distA = Math.Abs(GameMath.AngleDegDistance(prev.Value.x, ax))
        + Math.Abs(GameMath.AngleDegDistance(prev.Value.y, ay))
        + Math.Abs(GameMath.AngleDegDistance(prev.Value.z, az));
    float distB = Math.Abs(GameMath.AngleDegDistance(prev.Value.x, bx))
        + Math.Abs(GameMath.AngleDegDistance(prev.Value.y, by))
        + Math.Abs(GameMath.AngleDegDistance(prev.Value.z, bz));

    if (distB < distA) { degX = bx; degY = by; degZ = bz; }
    else { degX = ax; degY = ay; degZ = az; }
}

// Composes GetLocalTransformMatrix from `leaf` up through its parents and stops before
// `stopBeforeAncestor`. `startPoint` is a point in the local frame of `leaf`, for example (0,0,0,1) for its
// origin, or an offset from it such as a far corner or a face center. The result is the rest position of that
// point in the local space of `stopBeforeAncestor`. The From and RotationOrigin values of
// `stopBeforeAncestor` use the same space.
float[] LiftToAncestorSpace(ShapeElement leaf, ShapeElement stopBeforeAncestor, float[]? startPoint = null)
{
    float[] p = startPoint ?? new float[] { 0, 0, 0, 1 };
    float[] local = Mat4f.Create();
    float[] tmp = new float[4];
    for (ShapeElement? e = leaf; e != null && e != stopBeforeAncestor; e = e.ParentElement)
    {
        Mat4f.Identity(local);
        e.GetLocalTransformMatrix(0, local);
        Mat4f.MulWithVec4(local, p, tmp);
        Array.Copy(tmp, p, 4);
    }
    return p;
}

// Walks down from `root` to the true visual end of the chain and returns the full path, root first and leaf
// last. The pulley is a decorative rider grouped under a rope segment. It is not the end point of the rope,
// so it never counts as part of the real chain. This is also true when it is the only child at a fork. Its
// own children are only more decorative parts. At every fork, the walk therefore takes the child that is not
// `pulley`. If the pulley is the only child, the walk stops at the current element, which is the segment
// that holds the pulley.
List<ShapeElement> WalkToTrueLeaf(ShapeElement root, ShapeElement pulley)
{
    var path = new List<ShapeElement> { root };
    ShapeElement leaf = root;
    while (leaf.Children != null && leaf.Children.Length > 0)
    {
        ShapeElement? nonPulley = leaf.Children.FirstOrDefault(c => c != pulley);
        if (nonPulley == null) break;
        leaf = nonPulley;
        path.Add(leaf);
    }
    return path;
}

// Builds the matrix from the rotator parent space to the root parent space of `chain` at rest (angle 0).
float[] RestChainMatrix(ElementPose[] chain)
{
    float[] mC = Mat4f.Create();
    Mat4f.Identity(mC);
    float[] mB = Mat4f.Create();
    float[] mD = Mat4f.Create();
    foreach (ElementPose tf in chain)
    {
        Mat4f.Identity(mB);
        tf.ForElement.GetLocalTransformMatrix(0, mB, tf);
        Mat4f.Mul(mD, mC, mB);
        Mat4f.Copy(mC, mD);
    }
    return mC;
}

#endregion

#region Anchor capture

Sheet Capture(ElementPose[] chain, string ropeName, string pulleyName, string anchorName)
{
    ShapeElement rootElem = Find(ropeName);
    ShapeElement pulleyElem = Find(pulleyName);
    if (rootElem.From == null) throw new Exception($"{ropeName} has no From");

    float[] pivot = Sixteenths(rootElem.RotationOrigin);
    float[] from = Sixteenths(rootElem.From);

    float[] restRotation = Mat4f.Create();
    Mat4f.Identity(restRotation);
    Mat4f.RotateByXYZ(restRotation,
        (float)rootElem.RotationX * GameMath.DEG2RAD,
        (float)rootElem.RotationY * GameMath.DEG2RAD,
        (float)rootElem.RotationZ * GameMath.DEG2RAD);

    // The anchor is a fixed hull point under ORIGIN, not a descendant of rootElem, so its rest position is
    // captured in the local space of ORIGIN. Solve() aims the chain at `Anchor` (`target = mA * Anchor`).
    //
    // The anchor element is a box (the deck knot marker), not a point. The rope ties to the center of the
    // face of that box that faces the rope. The code compares the rest positions of all 6 face centers with
    // the natural rest position of the rope root and picks the closest. The anchors are rotated about 10Â°
    // and not identical, so a hardcoded "fore" axis would not work.
    ShapeElement anchorElem = Find(anchorName);
    ShapeElement origin = Find(OriginName);
    if (anchorElem.From == null || anchorElem.To == null) throw new Exception($"{anchorName} has no From/To");
    float[] anchorFrom = Sixteenths(anchorElem.From);
    float[] anchorTo = Sixteenths(anchorElem.To);
    float[] anchorExtent = { anchorTo[0] - anchorFrom[0], anchorTo[1] - anchorFrom[1], anchorTo[2] - anchorFrom[2] };
    float[] rootRestInOrigin = LiftToAncestorSpace(rootElem, origin);

    (float x, float y, float z) FaceCandidate(int axis, bool far) => axis switch
    {
        0 => (far ? anchorExtent[0] : 0f, anchorExtent[1] / 2f, anchorExtent[2] / 2f),
        1 => (anchorExtent[0] / 2f, far ? anchorExtent[1] : 0f, anchorExtent[2] / 2f),
        _ => (anchorExtent[0] / 2f, anchorExtent[1] / 2f, far ? anchorExtent[2] : 0f),
    };

    float[]? bestAnchor = null;
    float bestDistSq = float.MaxValue;
    for (int axis = 0; axis < 3; axis++)
    for (int sign = 0; sign < 2; sign++)
    {
        var (cx, cy, cz) = FaceCandidate(axis, sign == 1);
        float[] candidate = LiftToAncestorSpace(anchorElem, origin, new[] { cx, cy, cz, 1f });
        float distSq = (float)(Math.Pow(candidate[0] - rootRestInOrigin[0], 2)
            + Math.Pow(candidate[1] - rootRestInOrigin[1], 2) + Math.Pow(candidate[2] - rootRestInOrigin[2], 2));
        if (distSq < bestDistSq) { bestDistSq = distSq; bestAnchor = candidate; }
    }
    float[] anchor = bestAnchor!;

    // `offset`, the vector that Solve() rotates and scales, is the natural, unstretched reach of the chain:
    // from the root pivot to the rest position of the true terminal segment. It is not the anchor position.
    // The rendered rope follows its own natural direction, rotated and stretched as a rigid shape. The
    // rotation therefore carries the true chain direction onto the anchor direction, and the scale stretches
    // the true rest length to the anchor distance.
    //
    // The leaf is a box with extent, so its far corner counts toward the reach. An origin-only reach makes
    // Solve() over-stretch and overshoot the anchor. WalkToTrueLeaf never returns the pulley, so the leaf is
    // always a plain, un-keyframed part of the chain that scales with the rest. FixedTail is therefore zero.
    // Solve() and ReconstructPos keep FixedTail in case a future branch topology needs it.
    List<ShapeElement> leafPath = WalkToTrueLeaf(rootElem, pulleyElem);
    ShapeElement trueLeaf = leafPath[^1];
    if (trueLeaf.From == null || trueLeaf.To == null) throw new Exception($"{trueLeaf.Name} has no From/To");

    ElementPose[] leafChain = leafPath.Select(e => new ElementPose { ForElement = e }).ToArray();
    float[] mLeafRest = RestChainMatrix(leafChain);
    float[] leafFrom = Sixteenths(trueLeaf.From);
    float[] leafTo = Sixteenths(trueLeaf.To);
    float[] leafFarCorner = { leafTo[0] - leafFrom[0], leafTo[1] - leafFrom[1], leafTo[2] - leafFrom[2], 1 };
    float[] leafNaturalInRootParent = new float[4];
    Mat4f.MulWithVec4(mLeafRest, leafFarCorner, leafNaturalInRootParent);

    // The offset must be in the local frame of rootElem before its rotation. Solve() later rotates it again by
    // restRotation to place it back in the parent frame. leafNaturalInRootParent is already in that parent
    // frame, so the code first applies R^-1.
    float[] diff =
    {
        leafNaturalInRootParent[0] - pivot[0],
        leafNaturalInRootParent[1] - pivot[1],
        leafNaturalInRootParent[2] - pivot[2],
    };
    float[] invRestRotation = Mat4f.Create();
    Mat4f.Invert(invRestRotation, restRotation);
    float[] offset =
    {
        Dot(invRestRotation, 0, diff),
        Dot(invRestRotation, 1, diff),
        Dot(invRestRotation, 2, diff),
    };
    float[] fixedTail = { 0f, 0f, 0f };

    if (Math.Abs(offset[1]) < 1e-6f) throw new Exception($"{ropeName} offset has no axial run");

    // Anchor must stay the true fixed point in the space of ORIGIN. Do not reconstruct it as pivot+R*offset.
    // The expression `mA * sheet.Anchor` in Solve() expects an input in ORIGIN space. mA maps ORIGIN space to
    // the swung local space of the rope root at the current frame. An input that is already in local space
    // would get two transforms. The solved target would then collapse toward the frame of the rope root and
    // miss the real deck anchor.
    return new Sheet
    {
        RootElem = rootElem, Pivot = pivot, Offset = offset, FixedTail = fixedTail, RestRotation = restRotation,
        Anchor = anchor,
        PulleyElem = pulleyElem,
    };
}

#endregion

#region Solve

// Returns (rootRx,rootRy,rootRz,scale), or null if the solve is degenerate. That must not happen across the
// full +/-90 deg sweep. `prevAbs` is the running Euler state of the caller for this sheet. The method reads it
// to select the continuous branch. It then writes the absolute result of this frame (before the rest
// subtraction) into it for the next call.
(float rootRx, float rootRy, float rootRz, float scale)? Solve(Sheet sheet, float[] mA, ref (float x, float y, float z)? prevAbs)
{
    float[] target = new float[4];
    Mat4f.MulWithVec4(mA, sheet.Anchor, target);

    double dx = target[0] - sheet.Pivot[0];
    double dy = target[1] - sheet.Pivot[1];
    double dz = target[2] - sheet.Pivot[2];
    double lenSq = dx * dx + dy * dy + dz * dz;
    double len = Math.Sqrt(lenSq);
    if (len < 1e-9) return null;

    // u is the part that scales uniformly with s. f is FixedTail, which is zero unless the true end is the
    // pulley itself (see the comments in Capture). f is a constant term that does not scale. It stands for
    // geometry that the reciprocal stretch keyframe of the pulley holds at a constant size. The scaled vector
    // is (u.x+f.x, s*u.y+f.y, u.z+f.z). A solve of |scaled|^2 = lenSq for s needs only a completed square
    // along Y. The lateral (x,z) parts of f combine directly with those of u, and only the Y term depends on s.
    float[] u = sheet.Offset;
    float[] f = sheet.FixedTail;
    double lateral = Math.Pow((double)u[0] + f[0], 2) + Math.Pow((double)u[2] + f[2], 2);
    if (lenSq < lateral) return null;
    double yTarget = Math.Sqrt(lenSq - lateral); // |s*u.y + f.y|, never negative by construction.
    double s1 = (yTarget - f[1]) / u[1];
    double s2 = (-yTarget - f[1]) / u[1];
    // Only a positive stretch has a physical meaning. Prefer the positive root. If both roots are positive,
    // prefer the one closer to 1, which is the natural, almost unstretched configuration. The algebra also
    // allows a root near zero or below, which has no physical meaning.
    double s = (s1 > 0 && (s2 <= 0 || Math.Abs(s1 - 1) <= Math.Abs(s2 - 1))) ? s1 : s2;
    if (s <= 0) return null;

    float[] scaled = { u[0] + f[0], (float)(s * u[1]) + f[1], u[2] + f[2], 0 };
    float[] dirFrom = { Dot(sheet.RestRotation, 0, scaled), Dot(sheet.RestRotation, 1, scaled), Dot(sheet.RestRotation, 2, scaled) };
    if (!Normalize(dirFrom)) return null;

    float[] dirTo = { (float)(dx / len), (float)(dy / len), (float)(dz / len) };

    float[] quat = new float[4];
    Quaternionf.RotationTo(quat, dirFrom, dirTo);
    float[] mB = Mat4f.Create();
    Mat4f.FromRotationTranslation(mB, quat, new float[] { 0, 0, 0 });
    float[] mC = Mat4f.Create();
    Mat4f.Mul(mC, mB, sheet.RestRotation);

    ToEulerXYZ(mC, prevAbs, out float ex, out float ey, out float ez);
    prevAbs = (ex, ey, ez);

    return (ex - (float)sheet.RootElem.RotationX, ey - (float)sheet.RootElem.RotationY, ez - (float)sheet.RootElem.RotationZ, (float)s);
}

#endregion

#region Frame/angle mapping

// Returns the frame for a trim angle, rounded to the nearest integer frame. It matches the three authored
// keyframes of RotateSail exactly. Frame 0 = +90 (full port), frame 89 = 0 (dead ahead) and frame 179 = -90
// (full starboard). The two halves have slightly different slopes per frame (89/90 and 90/90), because the
// range is not split evenly around frame 89.
int FrameForAngle(float angleDeg) => (int)Math.Round(angleDeg >= 0f
    ? (90f - angleDeg) * (89f / 90f)
    : 89f - angleDeg, MidpointRounding.AwayFromZero);

#endregion

#region Bake and emit keyframes

const float BakeStepDeg = 15f;
// The 15deg grid is not tightened uniformly. Each sail-state change rebuilds the AnimationCache of the
// entity and processes the full keyframe set again (see "Sail billow intensity" in CLAUDE.md). The keyframe
// count is therefore a recurring cost during play, not a one-time load cost.
//
// RefineSide below adds local density adaptively for each branch and side. The criterion is the rendered
// position gap that the linear interpolation of the engine produces between two baked keyframes. Each
// sheet goes taut on a different side of the swing, so the density is not symmetric. CLAUDE.md
// ("Bounce near full feather") explains why a rotation-angle criterion failed.
const float PositionThresholdBlocks = 0.04f;
const int MaxRefineIterationsPerSide = 30;

var bakeAngles = new List<float>();
for (float angle = 90f; angle >= -90f; angle -= BakeStepDeg) bakeAngles.Add(angle);
bakeAngles = bakeAngles.Distinct().OrderByDescending(a => a).ToList();

// The walk starts at the rest pose (angle 0) and goes outward in both directions. A walk from +90 to -90
// would seed the Euler continuity at an extreme, where the solution choice is most ambiguous. Each of the
// positive and negative walks starts again at angle 0, so both stay continuous from a stable reference.
var positiveAngles = bakeAngles.Where(a => a > 0f).OrderBy(a => a).ToList();
var negativeAngles = bakeAngles.Where(a => a < 0f).OrderByDescending(a => a).ToList();

// How far the pulley blocks slide along their rope per unit of scale away from 1, in pixel units (like
// From/RotationOrigin). When the rope compresses, the pulley moves toward the root to clear the deck post.
// When the rope extends, it moves away from the root to clear a different post farther fore. The value is
// tuned in game. 6 and 10 still clipped the top half of the pulley block at full extension.
const float PulleyLiftPerScaleUnit = 14f;

var sb = new StringBuilder();
sb.Append("{\n");

for (int bi = 0; bi < branches.Length; bi++)
{
    Branch b = branches[bi];
    ShapeElement rotator = Find(RotatorName);
    ShapeElement clewRootElem = Find(b.ClewRoot);

    var path = new List<ShapeElement>();
    for (ShapeElement? e = clewRootElem; e != null; e = e.ParentElement)
    {
        path.Add(e);
        if (e == rotator) break;
    }
    if (path[^1] != rotator) throw new Exception($"{b.ClewRoot} is not under {RotatorName}");
    path.Reverse();

    // Rest pose ElementPose objects with all fields at their defaults, as input for GetLocalTransformMatrix.
    ElementPose[] chain = path.Select(e => new ElementPose { ForElement = e }).ToArray();

    Sheet stbd = Capture(chain, b.StbdRope, b.StbdPulley, AnchorR);
    Sheet port = Capture(chain, b.PortRope, b.PortPulley, AnchorL);
    Console.Error.WriteLine($"branch {b.SailRoot}: chain length {chain.Length}");
    Console.Error.WriteLine($"  stbd pivot=({stbd.Pivot[0]:R},{stbd.Pivot[1]:R},{stbd.Pivot[2]:R}) offset=({stbd.Offset[0]:R},{stbd.Offset[1]:R},{stbd.Offset[2]:R}) anchor=({stbd.Anchor[0]:R},{stbd.Anchor[1]:R},{stbd.Anchor[2]:R})");
    Console.Error.WriteLine($"  port pivot=({port.Pivot[0]:R},{port.Pivot[1]:R},{port.Pivot[2]:R}) offset=({port.Offset[0]:R},{port.Offset[1]:R},{port.Offset[2]:R}) anchor=({port.Anchor[0]:R},{port.Anchor[1]:R},{port.Anchor[2]:R})");

    sb.Append($"  \"{b.SailRoot}\": {{\n");
    var frameEntries = new Dictionary<int, string>();
    (float x, float y, float z)? prevStbd = null;
    (float x, float y, float z)? prevPort = null;

    // Reconstructs the real 3D position of the rope root from a solved (rootRx,rootRy,rootRz,scale) tuple.
    // The result is in the parent space of rootElem, the same space as sheet.Pivot. The composition is the
    // same as at runtime: RotateXYZ(base rotation + baked keyframe), then the scaled rest offset. The code uses
    // it for two purposes. It checks that Solve() is exact. In RefineSide, it measures what the linear
    // interpolation of the engine renders at a point between two baked keyframes.
    float[] ReconstructPos(Sheet sheet, (float rootRx, float rootRy, float rootRz, float scale) r)
    {
        float[] rot = Mat4f.Create();
        Mat4f.Identity(rot);
        Mat4f.RotateByXYZ(rot,
            (float)(sheet.RootElem.RotationX + r.rootRx) * GameMath.DEG2RAD,
            (float)(sheet.RootElem.RotationY + r.rootRy) * GameMath.DEG2RAD,
            (float)(sheet.RootElem.RotationZ + r.rootRz) * GameMath.DEG2RAD);
        float[] scaled = { sheet.Offset[0] + sheet.FixedTail[0], r.scale * sheet.Offset[1] + sheet.FixedTail[1], sheet.Offset[2] + sheet.FixedTail[2] };
        float[] recon = { Dot(rot, 0, scaled), Dot(rot, 1, scaled), Dot(rot, 2, scaled) };
        return new[] { sheet.Pivot[0] + recon[0], sheet.Pivot[1] + recon[1], sheet.Pivot[2] + recon[2] };
    }

    // Computes mA (from ORIGIN space to the space of the rope root parent of this branch, see Capture) for a
    // trim angle and solves both sheets against it. It is separate from BakeFrame so that the probes of
    // RefineSide can solve any angle with their own continuity seeds. The prevStbd/prevPort state of the
    // outer walk stays unchanged.
    ((float rootRx, float rootRy, float rootRz, float scale) stbd, (float rootRx, float rootRy, float rootRz, float scale) port)? SolveAngle(
        float angleDeg, ref (float x, float y, float z)? seedStbdRef, ref (float x, float y, float z)? seedPortRef)
    {
        int frame = FrameForAngle(angleDeg);

        // Only the sail branch root carries the swing. MastORIGIN and Mast1-6 stay in place, as in the
        // authored RotateSail keyframes. The chain still walks the full MastORIGIN..ClewRoot path, because
        // the static rest translations of Mast1-6 separate the anchor from the rope root.
        float[] mC = Mat4f.Create();
        Mat4f.Identity(mC);
        float[] mB = Mat4f.Create();
        float[] mD = Mat4f.Create();
        // The SailRoot keyframes lerp offsetX/Y/Z with rotationY between frames 0/89/179 (see the comment on
        // the Branch array). The same frame-fraction lerp here puts the solved rope root where the rendered
        // mesh is at this frame.
        float offsetT = frame <= 89 ? frame / 89f : (frame - 89) / 90f;
        float[] off0 = frame <= 89 ? b.Frame0Offset : new float[] { 0f, 0f, 0f };
        float[] off1 = frame <= 89 ? new float[] { 0f, 0f, 0f } : b.Frame179Offset;
        float sailOffX = GameMath.Lerp(off0[0], off1[0], offsetT) / 16f;
        float sailOffY = GameMath.Lerp(off0[1], off1[1], offsetT) / 16f;
        float sailOffZ = GameMath.Lerp(off0[2], off1[2], offsetT) / 16f;

        for (int i = 0; i < chain.Length; i++)
        {
            ElementPose tf = chain[i];
            if (chain[i].ForElement.Name == b.SailRoot) tf = new ElementPose
            {
                ForElement = chain[i].ForElement, degOffY = angleDeg,
                translateX = sailOffX, translateY = sailOffY, translateZ = sailOffZ,
            };
            Mat4f.Identity(mB);
            chain[i].ForElement.GetLocalTransformMatrix(0, mB, tf);
            Mat4f.Mul(mD, mC, mB);
            Mat4f.Copy(mC, mD);
        }
        float[] mA = Mat4f.Create();
        Mat4f.Invert(mA, mC);

        var rStbd = Solve(stbd, mA, ref seedStbdRef);
        var rPort = Solve(port, mA, ref seedPortRef);
        if (rStbd == null || rPort == null) return null;

        if (Environment.GetEnvironmentVariable("KFGEN_RESIDUAL") != null)
        {
            void CheckResidual(string label, Sheet sheet, (float rootRx, float rootRy, float rootRz, float scale) r)
            {
                float[] target = new float[4];
                Mat4f.MulWithVec4(mA, sheet.Anchor, target);
                float[] recon = ReconstructPos(sheet, r);
                float residual = (float)Math.Sqrt(Math.Pow(recon[0] - target[0], 2) + Math.Pow(recon[1] - target[1], 2) + Math.Pow(recon[2] - target[2], 2));
                if (residual > 1e-3f)
                    Console.Error.WriteLine($"  RESIDUAL branch={b.SailRoot} frame={frame} sheet={label} residual={residual:F5} (blocks)");

                // True-chain check. ReconstructPos assumes that the real terminus of the rope sits exactly at
                // pivot + Rot*(s*u), so that the whole natural chain from the root to its leaf scales by s.
                // This check verifies that against the real shape topology. It walks down from RootElem and
                // skips the PulleyElem subtree at each fork, because the pulley can branch off as a sibling.
                // It composes the real GetLocalTransformMatrix of each segment down to the leaf. The root
                // gets the solved rotation and scale. Each other segment is a plain [0,16,0] step that
                // inherits the cumulative scale. The check then compares the leaf position with the anchor.
                float pulleyScale = Math.Abs(r.scale) > 1e-6f ? 1f / r.scale : 1f;
                float pulleyLift = PulleyLiftPerScaleUnit * (r.scale - 1f);

                List<ShapeElement> segs = WalkToTrueLeaf(sheet.RootElem, sheet.PulleyElem);
                ShapeElement leaf = segs[^1];
                float[] m = Mat4f.Create();
                Mat4f.Identity(m);
                float[] step = Mat4f.Create();
                float[] tmp2 = Mat4f.Create();
                foreach (ShapeElement seg in segs)
                {
                    ElementPose tf = seg == sheet.RootElem
                        ? new ElementPose { ForElement = seg, degX = r.rootRx, degY = r.rootRy, degZ = r.rootRz, scaleX = 1, scaleY = r.scale, scaleZ = 1 }
                        : seg == sheet.PulleyElem
                            ? new ElementPose { ForElement = seg, scaleX = 1, scaleY = pulleyScale, scaleZ = 1, translateY = pulleyLift / 16f }
                            : new ElementPose { ForElement = seg };
                    Mat4f.Identity(step);
                    seg.GetLocalTransformMatrix(0, step, tf);
                    Mat4f.Mul(tmp2, m, step);
                    Mat4f.Copy(m, tmp2);
                }
                float[] leafFromB = Sixteenths(leaf.From);
                float[] leafToB = Sixteenths(leaf.To);
                float[] farCorner = { leafToB[0] - leafFromB[0], leafToB[1] - leafFromB[1], leafToB[2] - leafFromB[2], 1 };
                float[] truePos = new float[4];
                Mat4f.MulWithVec4(m, farCorner, truePos);
                float trueGap = (float)Math.Sqrt(Math.Pow(truePos[0] - target[0], 2) + Math.Pow(truePos[1] - target[1], 2) + Math.Pow(truePos[2] - target[2], 2));
                if (trueGap > 1e-3f)
                    Console.Error.WriteLine($"  TRUECHAIN branch={b.SailRoot} frame={frame} sheet={label} leaf={leaf.Name} gap={trueGap:F5} (blocks) scale={r.scale:F3}");
            }
            CheckResidual("stbd", stbd, rStbd.Value);
            CheckResidual("port", port, rPort.Value);
        }

        return (rStbd.Value, rPort.Value);
    }

    string? BakeFrame(float angleDeg)
    {
        int frame = FrameForAngle(angleDeg);
        var solved = SolveAngle(angleDeg, ref prevStbd, ref prevPort);
        if (solved == null)
        {
            Console.Error.WriteLine($"  WARNING: branch {b.SailRoot} frame {frame} (angle {angleDeg}) degenerate solve, skipped");
            return null;
        }
        (float rootRx, float rootRy, float rootRz, float scale) rStbd = solved.Value.stbd;
        (float rootRx, float rootRy, float rootRz, float scale) rPort = solved.Value.port;

        // rotShortestDistance* makes the runtime blend between adjacent baked frames take the short arc
        // instead of a plain lerp of the raw Euler values. This is the engine's own fix for angle-wrap
        // artifacts, and it costs nothing.
        //
        // Pulley reciprocal scale. The stretchY of the root multiplies down the whole chain, because plain
        // [0,16,0] bones have no scale of their own. A 1/scale on the pulley cancels that stretch.
        //
        // Pulley OffsetY. A fixed [0,16,0] step cannot absorb the length change of the rope. When the rope
        // compresses (scale < 1), the pulley rides close to the deck knot and post. When it extends
        // (scale > 1), the pulley clips through a different post farther fore. One symmetric, unclamped ramp
        // handles both: OffsetY is proportional to (scale - 1). It is negative (up the chain, toward the
        // root) when compressed and positive (down the chain) when extended. PulleyLiftPerScaleUnit is a
        // tuned constant, not a closed-form solve.
        //
        // offsetX and offsetZ must be written as 0 with offsetY. PositionSet of AnimationKeyFrameElement is
        // true if any offset axis is present, and lerpKeyFrameElement then reads .Value on all three. An
        // omitted axis throws "Nullable object must have a value" on every frame that has this element.
        float stbdPulleyScale = Math.Abs(rStbd.scale) > 1e-6f ? 1f / rStbd.scale : 1f;
        float portPulleyScale = Math.Abs(rPort.scale) > 1e-6f ? 1f / rPort.scale : 1f;
        float stbdLift = PulleyLiftPerScaleUnit * (rStbd.scale - 1f);
        float portLift = PulleyLiftPerScaleUnit * (rPort.scale - 1f);

        var lines = new List<string>
        {
            $"      \"{b.StbdRope}\": {{ \"rotationX\": {Fmt(rStbd.rootRx)}, \"rotationY\": {Fmt(rStbd.rootRy)}, \"rotationZ\": {Fmt(rStbd.rootRz)}, \"stretchX\": 1.0, \"stretchY\": {Fmt(rStbd.scale)}, \"stretchZ\": 1.0, \"rotShortestDistanceX\": true, \"rotShortestDistanceY\": true, \"rotShortestDistanceZ\": true }}",
            $"      \"{b.PortRope}\": {{ \"rotationX\": {Fmt(rPort.rootRx)}, \"rotationY\": {Fmt(rPort.rootRy)}, \"rotationZ\": {Fmt(rPort.rootRz)}, \"stretchX\": 1.0, \"stretchY\": {Fmt(rPort.scale)}, \"stretchZ\": 1.0, \"rotShortestDistanceX\": true, \"rotShortestDistanceY\": true, \"rotShortestDistanceZ\": true }}",
            $"      \"{b.StbdPulley}\": {{ \"stretchX\": 1.0, \"stretchY\": {Fmt(stbdPulleyScale)}, \"stretchZ\": 1.0, \"offsetX\": 0.0, \"offsetY\": {Fmt(stbdLift)}, \"offsetZ\": 0.0 }}",
            $"      \"{b.PortPulley}\": {{ \"stretchX\": 1.0, \"stretchY\": {Fmt(portPulleyScale)}, \"stretchZ\": 1.0, \"offsetX\": 0.0, \"offsetY\": {Fmt(portLift)}, \"offsetZ\": 0.0 }}",
        };

        return $"    \"{frame}\": {{\n" + string.Join(",\n", lines) + "\n    }";
    }

    (float rootRx, float rootRy, float rootRz, float scale) LerpRaw(
        (float rootRx, float rootRy, float rootRz, float scale) a, (float rootRx, float rootRy, float rootRz, float scale) b, float t) =>
        (GameMath.Lerp(a.rootRx, b.rootRx, t), GameMath.Lerp(a.rootRy, b.rootRy, t), GameMath.Lerp(a.rootRz, b.rootRz, t), GameMath.Lerp(a.scale, b.scale, t));

    float Dist(float[] a, float[] b) =>
        (float)Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2) + Math.Pow(a[2] - b[2], 2));

    // Bakes `angles`, walked in order away from zero and seeded from sideSeed*. For each adjacent pair, it
    // compares the true solved position at the midpoint with the position that the linear interpolation of
    // the engine renders there. That interpolation matches lerpKeyFrameElement: a raw lerp of rootRx/Y/Z and
    // scale at the true fractional frame. If the gap exceeds PositionThresholdBlocks, the method inserts the
    // midpoint. It repeats until stable or until MaxRefineIterationsPerSide. A midpoint that rounds to the
    // same baked frame as a neighbor is dropped, because the integer frame resolution is exhausted there.
    List<float> RefineSide(List<float> seedAngles, (float x, float y, float z)? sideSeedStbd, (float x, float y, float z)? sideSeedPort)
    {
        var angles = seedAngles.Distinct().OrderBy(a => Math.Abs(a)).ToList();
        for (int iter = 0; iter < MaxRefineIterationsPerSide; iter++)
        {
            var walkStbd = sideSeedStbd;
            var walkPort = sideSeedPort;
            var raws = new List<((float rootRx, float rootRy, float rootRz, float scale) stbd, (float rootRx, float rootRy, float rootRz, float scale) port)?>();
            foreach (float angle in angles) raws.Add(SolveAngle(angle, ref walkStbd, ref walkPort));

            var toInsert = new List<float>();
            for (int i = 1; i < angles.Count; i++)
            {
                var rawLo = raws[i - 1];
                var rawHi = raws[i];
                if (rawLo == null || rawHi == null) continue;

                int fLo = FrameForAngle(angles[i - 1]), fHi = FrameForAngle(angles[i]);
                float mid = (angles[i - 1] + angles[i]) / 2f;
                int fMid = FrameForAngle(mid);
                if (fMid == fLo || fMid == fHi) continue;

                float t = (fMid - fLo) / (float)(fHi - fLo);
                float[] stbdNaivePos = ReconstructPos(stbd, LerpRaw(rawLo.Value.stbd, rawHi.Value.stbd, t));
                float[] portNaivePos = ReconstructPos(port, LerpRaw(rawLo.Value.port, rawHi.Value.port, t));

                (float x, float y, float z)? probeStbd = null, probePort = null;
                var exact = SolveAngle(mid, ref probeStbd, ref probePort);
                if (exact == null) continue;
                float[] stbdExactPos = ReconstructPos(stbd, exact.Value.stbd);
                float[] portExactPos = ReconstructPos(port, exact.Value.port);

                if (Math.Max(Dist(stbdNaivePos, stbdExactPos), Dist(portNaivePos, portExactPos)) > PositionThresholdBlocks)
                    toInsert.Add(mid);
            }
            if (toInsert.Count == 0) break;
            angles.AddRange(toInsert);
            angles = angles.Distinct().OrderBy(a => Math.Abs(a)).ToList();
            if (iter == MaxRefineIterationsPerSide - 1)
                Console.Error.WriteLine($"  WARNING: branch {b.SailRoot} hit MaxRefineIterationsPerSide with {toInsert.Count} unresolved position violations remaining");
        }
        return angles;
    }

    // Start at angle 0 (dead ahead, frame 89), a stable anchor far from gimbal lock. Then walk outward in each
    // direction separately, with each walk seeded again from that same anchor (see the comment on
    // positiveAngles and negativeAngles above).
    string? zeroEntry = BakeFrame(0f);
    if (zeroEntry != null) frameEntries[FrameForAngle(0f)] = zeroEntry;
    (float x, float y, float z)? seedStbd = prevStbd;
    (float x, float y, float z)? seedPort = prevPort;

    var finalPositiveAngles = RefineSide(positiveAngles, seedStbd, seedPort);
    var finalNegativeAngles = RefineSide(negativeAngles, seedStbd, seedPort);
    Console.Error.WriteLine($"branch {b.SailRoot}: {finalPositiveAngles.Count} positive-side + {finalNegativeAngles.Count} negative-side frames after adaptive refinement (threshold {PositionThresholdBlocks} blocks)");

    prevStbd = seedStbd;
    prevPort = seedPort;
    foreach (float angle in finalPositiveAngles)
    {
        string? entry = BakeFrame(angle);
        if (entry != null) frameEntries[FrameForAngle(angle)] = entry;
    }

    prevStbd = seedStbd;
    prevPort = seedPort;
    foreach (float angle in finalNegativeAngles)
    {
        string? entry = BakeFrame(angle);
        if (entry != null) frameEntries[FrameForAngle(angle)] = entry;
    }

    sb.Append(string.Join(",\n", frameEntries.OrderBy(kv => kv.Key).Select(kv => kv.Value)));
    sb.Append('\n');
    sb.Append(bi == branches.Length - 1 ? "  }\n" : "  },\n");
}
sb.Append("}\n");

File.WriteAllText(outPath, sb.ToString());
Console.Error.WriteLine($"wrote {outPath}");

#endregion

#region Types

readonly record struct Branch(string SailRoot, string ClewRoot, string StbdRope, string PortRope, string StbdPulley, string PortPulley,
    float[] Frame0Offset, float[] Frame179Offset);

sealed class Sheet
{
    public required ShapeElement RootElem;
    public required float[] Pivot;
    public required float[] Offset;
    public required float[] FixedTail;
    public required float[] RestRotation;
    public required float[] Anchor;
    public required ShapeElement PulleyElem;
}

#endregion
