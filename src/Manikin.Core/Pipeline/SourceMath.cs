using System.Numerics;

namespace Manikin.Core.Pipeline;

public static class SourceMath
{
    public const float MetersToInches = 39.37007874f;
    public const float DegToRad = MathF.PI / 180.0f;
    public const float RadToDeg = 180.0f / MathF.PI;

    /// <summary>
    /// Converts a Unity Left-Handed Y-Up position or direction vector (+X right, +Y up, +Z forward)
    /// into Right-Handed Y-Up (-X right, +Y up, +Z forward).
    /// </summary>
    public static Vector3 UnityPositionToRh(Vector3 posLh) => new(-posLh.X, posLh.Y, posLh.Z);

    /// <summary>
    /// Converts a Unity Left-Handed Y-Up quaternion into Right-Handed Y-Up.
    /// </summary>
    public static Quaternion UnityRotationToRh(Quaternion rotLh)
    {
        var q = new Quaternion(rotLh.X, -rotLh.Y, -rotLh.Z, rotLh.W);
        return q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    /// <summary>
    /// Converts Right-Handed Y-Up Meters (+X left/right, +Y up, +Z forward)
    /// into Source Right-Handed Z-Up Inches (+X character-left, -Y character-forward, +Z up).
    /// Preserves handedness (det = +1).
    /// </summary>
    public static Vector3 MetersYUpToSourceInches(Vector3 p, float scaleFactor = 1.0f, bool flipForward180 = false)
    {
        float s = MetersToInches * scaleFactor;
        float x = flipForward180 ? -p.X : p.X;
        float z = flipForward180 ? -p.Z : p.Z;
        return new Vector3(x * s, -z * s, p.Y * s);
    }

    public static Vector3 DirectionYUpToSource(Vector3 d, bool flipForward180 = false)
    {
        float x = flipForward180 ? -d.X : d.X;
        float z = flipForward180 ? -d.Z : d.Z;
        var v = new Vector3(x, -z, d.Y);
        float lenSq = v.LengthSquared();
        return lenSq > 1e-10f ? v / MathF.Sqrt(lenSq) : Vector3.UnitZ;
    }

    /// <summary>
    /// Composes a Source SMD local transform matrix (row-vector System.Numerics convention):
    /// R = Rx(rx) * Ry(ry) * Rz(rz), with translation in row 4.
    /// Equivalent to column-vector R_col = Rz(rz) * Ry(ry) * Rx(rx).
    /// </summary>
    public static Matrix4x4 ComposeLocalMatrix(Vector3 pos, Vector3 eulerRad)
    {
        var m = Matrix4x4.CreateRotationX(eulerRad.X)
              * Matrix4x4.CreateRotationY(eulerRad.Y)
              * Matrix4x4.CreateRotationZ(eulerRad.Z);
        m.M41 = pos.X;
        m.M42 = pos.Y;
        m.M43 = pos.Z;
        return m;
    }

    /// <summary>
    /// Extracts Source SMD XYZ Euler angles (rx, ry, rz) in radians from a pure rotation matrix
    /// stored in System.Numerics row-vector form: M = Rx(rx) * Ry(ry) * Rz(rz).
    /// </summary>
    public static Vector3 ExtractSourceEuler(Matrix4x4 m)
    {
        // In row-vector form:
        // M = Rx(x) * Ry(y) * Rz(z):
        // M11 = cy*cz,            M12 = cy*sz,            M13 = -sy
        // M21 = sx*sy*cz - cx*sz, M22 = sx*sy*sz + cx*cz, M23 = sx*cy
        // M31 = cx*sy*cz + sx*sz, M32 = cx*sy*sz - sx*cz, M33 = cx*cy
        float sy = Math.Clamp(-m.M13, -1.0f, 1.0f);
        float ry = MathF.Asin(sy);
        float cy = MathF.Cos(ry);

        float rx, rz;
        if (MathF.Abs(cy) > 1e-5f)
        {
            rx = MathF.Atan2(m.M23, m.M33);
            rz = MathF.Atan2(m.M12, m.M11);
        }
        else
        {
            // Gimbal lock
            rx = MathF.Atan2(-m.M32, m.M22);
            rz = 0.0f;
        }

        return new Vector3(rx, ry, rz);
    }

    /// <summary>
    /// Extracts the pure orthonormal 3x3 rotation part of a Matrix4x4.
    /// </summary>
    public static Matrix4x4 ExtractRotationMatrix(Matrix4x4 m)
    {
        var r0 = new Vector3(m.M11, m.M12, m.M13);
        var r1 = new Vector3(m.M21, m.M22, m.M23);
        var r2 = new Vector3(m.M31, m.M32, m.M33);

        r0 = r0.LengthSquared() > 1e-10f ? Vector3.Normalize(r0) : Vector3.UnitX;
        r1 = r1 - Vector3.Dot(r1, r0) * r0;
        r1 = r1.LengthSquared() > 1e-10f ? Vector3.Normalize(r1) : Vector3.UnitY;
        r2 = Vector3.Cross(r0, r1);

        return new Matrix4x4(
            r0.X, r0.Y, r0.Z, 0f,
            r1.X, r1.Y, r1.Z, 0f,
            r2.X, r2.Y, r2.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    /// <summary>
    /// Builds a right-handed rotation matrix whose local +Z axis points along <paramref name="forwardDir"/>
    /// (used to orient $jigglebone bones so Source jiggle physics swings cleanly along bone length).
    /// When <paramref name="outwardYHint"/> is provided, local +Y is aligned with the outward normal
    /// orthogonal to +Z so Source <c>pitch_constraint</c> positive angles swing reliably outward
    /// (away from the head/forehead) and negative angles swing inward.
    /// </summary>
    public static Matrix4x4 BuildRotationWithLocalZ(Vector3 forwardDir, Vector3? outwardYHint = null)
    {
        Vector3 z = forwardDir.LengthSquared() > 1e-8f ? Vector3.Normalize(forwardDir) : -Vector3.UnitZ;
        if (outwardYHint.HasValue)
        {
            Vector3 yProj = outwardYHint.Value - Vector3.Dot(outwardYHint.Value, z) * z;
            if (yProj.LengthSquared() > 1e-6f)
            {
                Vector3 yOut = Vector3.Normalize(yProj);
                Vector3 xOut = Vector3.Cross(yOut, z);
                if (xOut.LengthSquared() > 1e-6f)
                {
                    xOut = Vector3.Normalize(xOut);
                    yOut = Vector3.Cross(z, xOut);
                    return new Matrix4x4(
                        xOut.X, xOut.Y, xOut.Z, 0f,
                        yOut.X, yOut.Y, yOut.Z, 0f,
                        z.X, z.Y, z.Z, 0f,
                        0f, 0f, 0f, 1f);
                }
            }
        }

        Vector3 upRef = MathF.Abs(Vector3.Dot(z, Vector3.UnitY)) < 0.95f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 x = Vector3.Normalize(Vector3.Cross(upRef, z));
        Vector3 y = Vector3.Cross(z, x);

        return new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    /// <summary>
    /// Builds a right-handed orthonormal rotation matrix from primary +X axis and a secondary +Y hint.
    /// </summary>
    public static Matrix4x4 BuildBasisFromXAndYHint(Vector3 xAxis, Vector3 yHint)
    {
        Vector3 x = xAxis.LengthSquared() > 1e-10f ? Vector3.Normalize(xAxis) : Vector3.UnitX;
        Vector3 y = yHint - Vector3.Dot(yHint, x) * x;
        if (y.LengthSquared() <= 1e-8f)
        {
            Vector3 fallback = MathF.Abs(Vector3.Dot(x, Vector3.UnitY)) < 0.9f ? Vector3.UnitY : Vector3.UnitZ;
            y = fallback - Vector3.Dot(fallback, x) * x;
        }
        y = Vector3.Normalize(y);
        Vector3 z = Vector3.Cross(x, y);

        return new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    /// <summary>
    /// Builds a right-handed orthonormal rotation matrix from primary +X axis and a secondary +Z hint.
    /// </summary>
    public static Matrix4x4 BuildBasisFromXAndZHint(Vector3 xAxis, Vector3 zHint)
    {
        Vector3 x = xAxis.LengthSquared() > 1e-10f ? Vector3.Normalize(xAxis) : Vector3.UnitX;
        Vector3 z = zHint - Vector3.Dot(zHint, x) * x;
        if (z.LengthSquared() <= 1e-8f)
        {
            Vector3 fallback = MathF.Abs(Vector3.Dot(x, Vector3.UnitZ)) < 0.9f ? Vector3.UnitZ : Vector3.UnitY;
            z = fallback - Vector3.Dot(fallback, x) * x;
        }
        z = Vector3.Normalize(z);
        Vector3 y = Vector3.Cross(z, x);

        return new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    /// <summary>
    /// Builds the minimum-arc (swing-only) unit quaternion that rotates <paramref name="fromDirection"/>
    /// onto <paramref name="toDirection"/> without introducing roll/twist around the bone axis.
    /// Safely handles parallel (0 deg) and anti-parallel (180 deg) degenerate cases.
    /// </summary>
    public static Quaternion CreateFromToRotation(Vector3 fromDirection, Vector3 toDirection)
    {
        if (fromDirection.LengthSquared() <= 1e-10f || toDirection.LengthSquared() <= 1e-10f)
            return Quaternion.Identity;

        Vector3 from = Vector3.Normalize(fromDirection);
        Vector3 to = Vector3.Normalize(toDirection);
        float dot = Math.Clamp(Vector3.Dot(from, to), -1.0f, 1.0f);

        if (dot >= 1.0f - 1e-6f)
            return Quaternion.Identity;

        if (dot <= -1.0f + 1e-6f)
        {
            Vector3 ortho = Vector3.Cross(Vector3.UnitX, from);
            if (ortho.LengthSquared() <= 1e-6f)
                ortho = Vector3.Cross(Vector3.UnitY, from);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(ortho), MathF.PI);
        }

        Vector3 cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross.X, cross.Y, cross.Z, 1.0f + dot));
    }
}

/// <summary>
/// Unit Dual Quaternion for volume-preserving Dual Quaternion Skinning (DQS, Kavan et al.).
/// Prevents candy-wrapper wrist/elbow collapse under large bone roll rotations (~90 deg).
/// </summary>
public readonly struct DualQuaternion
{
    public readonly Quaternion Real;
    public readonly Quaternion Dual;

    public static readonly DualQuaternion Identity = new(Quaternion.Identity, new Quaternion(0f, 0f, 0f, 0f));

    public DualQuaternion(Quaternion real, Quaternion dual)
    {
        Real = real;
        Dual = dual;
    }

    public static DualQuaternion FromRotationTranslation(Quaternion rotation, Vector3 translation)
    {
        Quaternion qr = rotation.LengthSquared() > 1e-12f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
        Quaternion tq = new(translation.X, translation.Y, translation.Z, 0f);
        Quaternion qd = (tq * qr) * 0.5f;
        return new DualQuaternion(qr, qd);
    }

    public static DualQuaternion FromRigidMatrix(Matrix4x4 rigidTransform)
    {
        Matrix4x4 rotMat = SourceMath.ExtractRotationMatrix(rigidTransform);
        Quaternion qr = Quaternion.CreateFromRotationMatrix(rotMat);
        return FromRotationTranslation(qr, rigidTransform.Translation);
    }

    public DualQuaternion Normalized()
    {
        float len = Real.Length();
        if (len <= 1e-8f)
            return Identity;

        float invLen = 1.0f / len;
        Quaternion qr = Real * invLen;
        Quaternion qd = Dual * invLen;
        // Enforce orthogonality dot(qr, qd) == 0 for a strict unit dual quaternion
        float dot = Quaternion.Dot(qr, qd);
        qd -= qr * dot;
        return new DualQuaternion(qr, qd);
    }

    public Vector3 ExtractTranslation()
    {
        Quaternion tq = (Dual * Quaternion.Conjugate(Real)) * 2.0f;
        return new Vector3(tq.X, tq.Y, tq.Z);
    }

    public Vector3 TransformPoint(Vector3 p)
    {
        return Vector3.Transform(p, Real) + ExtractTranslation();
    }

    public Vector3 TransformNormal(Vector3 n)
    {
        Vector3 r = Vector3.Transform(n, Real);
        return r.LengthSquared() > 1e-10f ? Vector3.Normalize(r) : n;
    }
}
