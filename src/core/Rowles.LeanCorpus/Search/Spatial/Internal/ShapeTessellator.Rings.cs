namespace Rowles.LeanCorpus.Search.Spatial.Internal;

internal static partial class ShapeTessellator
{
    private static List<WorkTriangle> Triangulate(List<WorkVertex> shell, List<List<WorkVertex>> holes)
    {
        long inputVertexCount = shell.Count;
        foreach (List<WorkVertex> hole in holes)
        {
            inputVertexCount = checked(inputVertexCount + hole.Count);
            if (inputVertexCount > MaximumInputVertices)
                throw new ArgumentException($"A polygon cannot contain more than {MaximumInputVertices} shell and hole vertices.");
        }
        NormaliseRing(shell, counterClockwise: true, "shell");
        foreach (List<WorkVertex> hole in holes)
            NormaliseRing(hole, counterClockwise: false, "hole");
        ValidateHoles(shell, holes);

        List<WorkTriangle> triangles;
        if (holes.Count == 0 && TryTriangulateConvex(shell, out List<WorkTriangle> convexTriangles))
            triangles = convexTriangles;
        else
        {
            var merged = new List<WorkVertex>(shell);
            foreach (List<WorkVertex> hole in holes
                .OrderByDescending(static ring => ring[RightmostIndex(ring)].X)
                .ThenBy(static ring => ring[RightmostIndex(ring)].Y))
                merged = BridgeHole(merged, hole, shell, holes);
            triangles = EarClip(merged);
        }
        SwapThinTriangles(triangles);

        double expectedArea = Math.Abs(Area(shell));
        foreach (List<WorkVertex> hole in holes)
            expectedArea -= Math.Abs(Area(hole));
        double actualArea = 0;
        foreach (WorkTriangle triangle in triangles)
            actualArea += SignedArea(triangle.A.X, triangle.A.Y, triangle.B.X, triangle.B.Y, triangle.C.X, triangle.C.Y) / 2;
        double tolerance = Math.Max(1e-12, Math.Abs(expectedArea) * 1e-10);
        if (expectedArea <= 0 || Math.Abs(actualArea - expectedArea) > tolerance)
            throw new ArgumentException("Shape tessellation did not preserve the polygon area.");
        return triangles;
    }

    private static bool TryTriangulateConvex(List<WorkVertex> polygon, out List<WorkTriangle> triangles)
    {
        triangles = [];
        if (polygon.Count < 3)
            return false;
        for (int i = 0; i < polygon.Count; i++)
        {
            WorkVertex a = polygon[i];
            WorkVertex b = polygon[(i + 1) % polygon.Count];
            WorkVertex c = polygon[(i + 2) % polygon.Count];
            if (SignedArea(a.X, a.Y, b.X, b.Y, c.X, c.Y) <= 0)
                return false;
        }

        triangles = new List<WorkTriangle>(polygon.Count - 2);
        for (int i = 1; i + 1 < polygon.Count; i++)
        {
            WorkVertex a = polygon[0];
            WorkVertex b = polygon[i];
            WorkVertex c = polygon[i + 1];
            triangles.Add(new WorkTriangle(
                a,
                b,
                c,
                i == 1 && a.SourceToNext,
                b.SourceToNext,
                i + 1 == polygon.Count - 1 && c.SourceToNext));
        }
        return true;
    }

    private static void NormaliseRing(List<WorkVertex> ring, bool counterClockwise, string parameterName)
    {
        RemoveConsecutiveDuplicates(ring);
        RemoveCollinearVertices(ring);

        if (ring.Count < 3 || Math.Abs(Area(ring)) <= 1e-12)
            throw new ArgumentException("A polygon ring must retain at least three non-collinear quantised vertices.", parameterName);

        bool isCounterClockwise = Area(ring) > 0;
        if (isCounterClockwise != counterClockwise)
            ReverseRing(ring);
    }

    private static void RemoveConsecutiveDuplicates(List<WorkVertex> ring)
    {
        if (ring.Count > 1 && SamePosition(ring[0], ring[^1].X, ring[^1].Y))
            ring.RemoveAt(ring.Count - 1);

        for (int i = 0; i < ring.Count && ring.Count > 1;)
        {
            int next = (i + 1) % ring.Count;
            if (SamePosition(ring[i], ring[next].X, ring[next].Y))
            {
                if (next == 0)
                {
                    ring[0] = ring[0] with { SourceToNext = ring[^1].SourceToNext };
                    ring.RemoveAt(ring.Count - 1);
                }
                else
                {
                    ring[i] = ring[i] with { SourceToNext = ring[i].SourceToNext && ring[next].SourceToNext };
                    ring.RemoveAt(next);
                }
            }
            else
                i++;
        }
    }

    private static void RemoveCollinearVertices(List<WorkVertex> ring)
    {
        bool changed;
        do
        {
            changed = false;
            if (ring.Count < 3)
                break;
            for (int i = 0; i < ring.Count; i++)
            {
                int previous = (i + ring.Count - 1) % ring.Count;
                int next = (i + 1) % ring.Count;
                WorkVertex a = ring[previous];
                WorkVertex b = ring[i];
                WorkVertex c = ring[next];
                if (SignedArea(a.X, a.Y, b.X, b.Y, c.X, c.Y) != 0 || !OnSegment(a, c, b))
                    continue;
                ring[previous] = a with { SourceToNext = a.SourceToNext && b.SourceToNext };
                ring.RemoveAt(i);
                changed = true;
                break;
            }
        } while (changed);
    }

    private static void ReverseRing(List<WorkVertex> ring)
    {
        var reversed = new WorkVertex[ring.Count];
        for (int i = 0; i < ring.Count; i++)
        {
            int oldIndex = ring.Count - 1 - i;
            int oldPrevious = (oldIndex + ring.Count - 1) % ring.Count;
            reversed[i] = ring[oldIndex] with { SourceToNext = ring[oldPrevious].SourceToNext };
        }
        ring.Clear();
        ring.AddRange(reversed);
    }

    private static void ValidateHoles(IReadOnlyList<WorkVertex> shell, IReadOnlyList<List<WorkVertex>> holes)
    {
        for (int i = 0; i < holes.Count; i++)
        {
            List<WorkVertex> hole = holes[i];
            if (!PointInRing(hole[0].X, hole[0].Y, shell) || RingsIntersect(shell, hole))
                throw new ArgumentException("A quantised polygon hole must lie inside the shell without touching its boundary.");
            for (int j = 0; j < i; j++)
            {
                List<WorkVertex> previous = holes[j];
                if (RingsIntersect(hole, previous)
                    || PointInRing(hole[0].X, hole[0].Y, previous)
                    || PointInRing(previous[0].X, previous[0].Y, hole))
                    throw new ArgumentException("Quantised polygon holes must not touch or overlap.");
            }
        }
    }

    private static List<WorkVertex> BridgeHole(
        List<WorkVertex> outer,
        List<WorkVertex> hole,
        IReadOnlyList<WorkVertex> originalShell,
        IReadOnlyList<List<WorkVertex>> allHoles)
    {
        int holeIndex = RightmostIndex(hole);
        WorkVertex holeVertex = hole[holeIndex];
        int outerIndex = -1;
        var candidates = new List<BridgeCandidate>(outer.Count);
        for (int candidateIndex = 0; candidateIndex < outer.Count; candidateIndex++)
        {
            WorkVertex candidate = outer[candidateIndex];
            double dx = candidate.X - holeVertex.X;
            double dy = candidate.Y - holeVertex.Y;
            double distance = dx * dx + dy * dy;
            candidates.Add(new BridgeCandidate(distance, candidate.X, candidate.Y, candidateIndex));
        }
        candidates.Sort(static (first, second) =>
        {
            int comparison = first.DistanceSquared.CompareTo(second.DistanceSquared);
            if (comparison != 0)
                return comparison;
            comparison = first.X.CompareTo(second.X);
            if (comparison != 0)
                return comparison;
            comparison = first.Y.CompareTo(second.Y);
            return comparison != 0 ? comparison : first.Index.CompareTo(second.Index);
        });
        foreach (BridgeCandidate candidate in candidates)
        {
            if (FacesInterior(outer, candidate.Index, holeVertex)
                && BridgeIsVisible(holeVertex, outer[candidate.Index], outer, hole, originalShell, allHoles))
            {
                outerIndex = candidate.Index;
                break;
            }
        }

        if (outerIndex < 0)
            throw new ArgumentException("A polygon hole has no visible bridge to the shell.");

        return SpliceHoleIntoRing(outer, outerIndex, hole, holeIndex);
    }

    private static List<WorkVertex> SpliceHoleIntoRing(
        List<WorkVertex> outer, int outerIndex, List<WorkVertex> hole, int holeIndex)
    {
        var merged = new List<WorkVertex>(checked(outer.Count + hole.Count + 2));
        for (int i = 0; i <= outerIndex; i++)
        {
            WorkVertex vertex = outer[i];
            if (i == outerIndex)
                vertex = vertex with { SourceToNext = false };
            merged.Add(vertex);
        }

        for (int i = 0; i < hole.Count; i++)
            merged.Add(hole[(holeIndex + i) % hole.Count]);
        WorkVertex duplicateHole = hole[holeIndex] with { SourceToNext = false };
        merged.Add(duplicateHole);
        WorkVertex duplicateOuter = outer[outerIndex] with { SourceToNext = outer[outerIndex].SourceToNext };
        merged.Add(duplicateOuter);

        for (int i = outerIndex + 1; i < outer.Count; i++)
            merged.Add(outer[i]);
        return merged;
    }

    /// <summary>
    /// Whether a point lies between the two sides that meet at a corner, on the inner side. A corner that already carries a
    /// bridge is listed more than once, and each copy faces a different part of the interior.
    /// </summary>
    private static bool FacesInterior(IReadOnlyList<WorkVertex> ring, int index, WorkVertex point)
    {
        WorkVertex before = ring[(index + ring.Count - 1) % ring.Count];
        WorkVertex corner = ring[index];
        WorkVertex after = ring[(index + 1) % ring.Count];
        bool insideFirst = SignedArea(before.X, before.Y, corner.X, corner.Y, point.X, point.Y) > 0;
        bool insideSecond = SignedArea(corner.X, corner.Y, after.X, after.Y, point.X, point.Y) > 0;
        return SignedArea(before.X, before.Y, corner.X, corner.Y, after.X, after.Y) > 0
            ? insideFirst && insideSecond
            : insideFirst || insideSecond;
    }

    private static bool BridgeIsVisible(
        WorkVertex holeVertex,
        WorkVertex outerVertex,
        IReadOnlyList<WorkVertex> currentOuter,
        IReadOnlyList<WorkVertex> currentHole,
        IReadOnlyList<WorkVertex> originalShell,
        IReadOnlyList<List<WorkVertex>> allHoles)
    {
        if (SamePosition(holeVertex, outerVertex.X, outerVertex.Y))
            return false;
        if (RingHasIntersection(holeVertex, outerVertex, currentOuter)
            || RingHasIntersection(holeVertex, outerVertex, originalShell))
            return false;
        for (int i = 0; i < allHoles.Count; i++)
            if (RingHasIntersection(holeVertex, outerVertex, allHoles[i]))
                return false;

        double midpointX = (holeVertex.X + outerVertex.X) / 2;
        double midpointY = (holeVertex.Y + outerVertex.Y) / 2;
        if (!PointInRing(midpointX, midpointY, originalShell))
            return false;
        foreach (List<WorkVertex> hole in allHoles)
            if (PointInRing(midpointX, midpointY, hole))
                return false;
        return !PointInRing(midpointX, midpointY, currentHole);
    }

    private static bool RingHasIntersection(double ax, double ay, double bx, double by, IReadOnlyList<WorkVertex> ring)
    {
        for (int i = 0; i < ring.Count; i++)
        {
            WorkVertex first = ring[i];
            WorkVertex second = ring[(i + 1) % ring.Count];
            if ((SamePosition(first, ax, ay) || SamePosition(first, bx, by)
                || SamePosition(second, ax, ay) || SamePosition(second, bx, by)))
                continue;
            if (SegmentsIntersect(ax, ay, bx, by, first.X, first.Y, second.X, second.Y))
                return true;
        }
        return false;
    }

    private static bool RingHasIntersection(WorkVertex a, WorkVertex b, IReadOnlyList<WorkVertex> ring)
        => RingHasIntersection(a.X, a.Y, b.X, b.Y, ring);

    private static int RightmostIndex(IReadOnlyList<WorkVertex> ring)
    {
        int best = 0;
        for (int i = 1; i < ring.Count; i++)
            if (ring[i].X > ring[best].X || (ring[i].X == ring[best].X && ring[i].Y < ring[best].Y)) // NOSONAR: S1244, exact ties are broken by the other coordinate.
                best = i;
        return best;
    }

    private static List<WorkTriangle> EarClip(List<WorkVertex> polygon)
    {
        if (polygon.Count > MaximumInputVertices * 2)
            throw new ArgumentException("A polygon with holes exceeds the bounded tessellation vertex count.");
        int[] previous = new int[polygon.Count];
        int[] next = new int[polygon.Count];
        var active = new bool[polygon.Count];
        for (int i = 0; i < polygon.Count; i++)
        {
            previous[i] = (i + polygon.Count - 1) % polygon.Count;
            next[i] = (i + 1) % polygon.Count;
            active[i] = true;
        }
        var triangles = new List<WorkTriangle>(Math.Max(1, polygon.Count - 2));
        EarZOrderIndex? zOrder = polygon.Count >= 64 ? new EarZOrderIndex(polygon) : null;
        long maximumIterations = 2 * ((long)polygon.Count * polygon.Count + polygon.Count);
        long iterations = 0;
        int activeCount = polygon.Count;
        int head = 0;

        // Joining two sides of which only one is outline marks too much, so that waits until nothing else can be removed.
        bool lastResort = false;
        while (activeCount > 3)
        {
            bool removed = false;
            int currentIndex = head;
            for (int position = 0; position < activeCount; position++)
            {
                if (++iterations > maximumIterations)
                    throw new ArgumentException("Shape tessellation exceeded its bounded ear-clipping work limit.");
                int previousIndex = previous[currentIndex];
                int nextIndex = next[currentIndex];
                WorkVertex a = polygon[previousIndex];
                WorkVertex b = polygon[currentIndex];
                WorkVertex c = polygon[nextIndex];
                double area = SignedArea(a.X, a.Y, b.X, b.Y, c.X, c.Y);
                if (area == 0 && OnSegment(a, c, b))
                {
                    if (a.SourceToNext != b.SourceToNext && !lastResort)
                    {
                        currentIndex = nextIndex;
                        continue;
                    }
                    polygon[previousIndex] = a with { SourceToNext = a.SourceToNext || b.SourceToNext };
                    RemoveEarVertex(currentIndex, previousIndex, nextIndex, previous, next, active);
                    activeCount--;
                    if (currentIndex == head)
                        head = nextIndex;
                    removed = true;
                    break;
                }
                if (area <= 0 || !IsEar(
                    previousIndex, currentIndex, nextIndex, head, activeCount,
                    next, active, polygon, zOrder))
                {
                    currentIndex = next[currentIndex];
                    continue;
                }

                triangles.Add(new WorkTriangle(a, b, c, a.SourceToNext, b.SourceToNext, false));
                polygon[previousIndex] = a with { SourceToNext = false };
                RemoveEarVertex(currentIndex, previousIndex, nextIndex, previous, next, active);
                activeCount--;
                if (currentIndex == head)
                    head = nextIndex;
                removed = true;
                break;
            }

            if (!removed && lastResort)
                throw new ArgumentException("Shape tessellation could not find a valid ear in the polygon.");
            lastResort = !removed;
        }

        int finalIndexA = head;
        int finalIndexB = next[finalIndexA];
        int finalIndexC = next[finalIndexB];
        WorkVertex finalA = polygon[finalIndexA];
        WorkVertex finalB = polygon[finalIndexB];
        WorkVertex finalC = polygon[finalIndexC];
        if (SignedArea(finalA.X, finalA.Y, finalB.X, finalB.Y, finalC.X, finalC.Y) <= 0)
            throw new ArgumentException("Shape tessellation ended with a degenerate polygon remainder.");
        triangles.Add(new WorkTriangle(
            finalA, finalB, finalC,
            finalA.SourceToNext, finalB.SourceToNext, finalC.SourceToNext));
        return triangles;
    }

    /// <summary>
    /// Replaces triangles too thin to survive rounding, which would lose the marks of their sides. Such a triangle and its
    /// neighbour along its longest side cover the same area when they are divided the other way.
    /// </summary>
    private static void SwapThinTriangles(List<WorkTriangle> triangles)
    {
        var thinIndexes = new Queue<int>();
        for (int i = 0; i < triangles.Count; i++)
            if (IsThin(triangles[i]))
                thinIndexes.Enqueue(i);
        if (thinIndexes.Count == 0)
            return;

        var bySide = new Dictionary<(double FromX, double FromY, double ToX, double ToY), int>(triangles.Count * 3);
        for (int i = 0; i < triangles.Count; i++)
            Index(i);

        // A thin triangle beside another has to wait for that one, so go round again for as long as any can be replaced.
        for (int waiting = 0; waiting < thinIndexes.Count;)
        {
            int i = thinIndexes.Dequeue();
            if (!IsThin(triangles[i]) || TrySwap(i))
                waiting = 0;
            else
            {
                thinIndexes.Enqueue(i);
                waiting++;
            }
        }

        bool TrySwap(int i)
        {
            WorkTriangle thin = StartingAtLongestSide(triangles[i]);
            if (!bySide.TryGetValue((thin.B.X, thin.B.Y, thin.A.X, thin.A.Y), out int neighbourIndex))
                return false;
            WorkTriangle neighbour = triangles[neighbourIndex];
            while (!SamePosition(neighbour.A, thin.B.X, thin.B.Y))
                neighbour = Turn(neighbour);

            var first = new WorkTriangle(thin.A, neighbour.C, thin.C, neighbour.EdgeBC, false, thin.EdgeCA);
            var second = new WorkTriangle(neighbour.C, thin.B, thin.C, neighbour.EdgeCA, thin.EdgeBC, false);
            if (IsThin(first) || IsThin(second))
                return false;
            triangles[i] = first;
            triangles[neighbourIndex] = second;
            Index(i);
            Index(neighbourIndex);
            return true;
        }

        void Index(int index)
        {
            WorkTriangle triangle = triangles[index];
            bySide[(triangle.A.X, triangle.A.Y, triangle.B.X, triangle.B.Y)] = index;
            bySide[(triangle.B.X, triangle.B.Y, triangle.C.X, triangle.C.Y)] = index;
            bySide[(triangle.C.X, triangle.C.Y, triangle.A.X, triangle.A.Y)] = index;
        }
    }

    private static WorkTriangle Turn(WorkTriangle triangle)
        => new(triangle.B, triangle.C, triangle.A, triangle.EdgeBC, triangle.EdgeCA, triangle.EdgeAB);

    private static WorkTriangle StartingAtLongestSide(WorkTriangle triangle)
    {
        double ab = LengthSquared(triangle.A, triangle.B);
        double bc = LengthSquared(triangle.B, triangle.C);
        double ca = LengthSquared(triangle.C, triangle.A);
        if (ab >= bc && ab >= ca)
            return triangle;
        return bc >= ca ? Turn(triangle) : Turn(Turn(triangle));
    }

    /// <summary>Whether a triangle is so much longer than it is wide that rounding its corners could flatten it.</summary>
    private static bool IsThin(WorkTriangle triangle)
    {
        double longest = Math.Max(
            LengthSquared(triangle.A, triangle.B),
            Math.Max(LengthSquared(triangle.B, triangle.C), LengthSquared(triangle.C, triangle.A)));
        return SignedArea(triangle.A.X, triangle.A.Y, triangle.B.X, triangle.B.Y, triangle.C.X, triangle.C.Y) <= 1e-7 * longest;
    }

    private static double LengthSquared(WorkVertex from, WorkVertex to)
        => ((to.X - from.X) * (to.X - from.X)) + ((to.Y - from.Y) * (to.Y - from.Y));

    private static void RemoveEarVertex(
        int current,
        int previousIndex,
        int nextIndex,
        int[] previous,
        int[] next,
        bool[] active)
    {
        next[previousIndex] = nextIndex;
        previous[nextIndex] = previousIndex;
        active[current] = false;
    }

    private static bool IsEar(
        int previousIndex,
        int currentIndex,
        int nextIndex,
        int head,
        int activeCount,
        int[] next,
        bool[] active,
        IReadOnlyList<WorkVertex> polygon,
        EarZOrderIndex? zOrder)
    {
        WorkVertex a = polygon[previousIndex];
        WorkVertex b = polygon[currentIndex];
        WorkVertex c = polygon[nextIndex];
        double midpointX = (a.X + c.X) / 2;
        double midpointY = (a.Y + c.Y) / 2;
        if (DiagonalIntersects(a, c, previousIndex, nextIndex, head, activeCount, next, polygon)
            || !PointInRing(midpointX, midpointY, head, activeCount, next, polygon))
            return false;

        if (zOrder is not null)
        {
            return !zOrder.ContainsInteriorVertex(a, b, c, previousIndex, currentIndex, nextIndex, active, polygon);
        }

        int vertexIndex = head;
        for (int i = 0; i < activeCount; i++)
        {
            if (vertexIndex != previousIndex && vertexIndex != currentIndex && vertexIndex != nextIndex)
            {
                WorkVertex point = polygon[vertexIndex];
                if (!SamePosition(point, a.X, a.Y) && !SamePosition(point, b.X, b.Y) && !SamePosition(point, c.X, c.Y)
                    && PointInTriangle(point, a, b, c))
                    return false;
            }
            vertexIndex = next[vertexIndex];
        }
        return true;
    }

    private static bool PointInTriangle(WorkVertex point, WorkVertex a, WorkVertex b, WorkVertex c)
    {
        double ab = SignedArea(a.X, a.Y, b.X, b.Y, point.X, point.Y);
        double bc = SignedArea(b.X, b.Y, c.X, c.Y, point.X, point.Y);
        double ca = SignedArea(c.X, c.Y, a.X, a.Y, point.X, point.Y);
        return ab >= 0 && bc >= 0 && ca >= 0;
    }

    private static bool PointInRing(double x, double y, IReadOnlyList<WorkVertex> ring)
    {
        bool inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            WorkVertex a = ring[i];
            WorkVertex b = ring[j];
            if (OnSegment(a, b, x, y))
                return true;
            if (((a.Y > y) != (b.Y > y))
                && x < ((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private static bool PointInRing(
        double x,
        double y,
        int head,
        int activeCount,
        int[] next,
        IReadOnlyList<WorkVertex> polygon)
    {
        bool inside = false;
        int first = head;
        for (int i = 0; i < activeCount; i++)
        {
            int second = next[first];
            WorkVertex a = polygon[first];
            WorkVertex b = polygon[second];
            if (OnSegment(a, b, x, y))
                return true;
            if (((a.Y > y) != (b.Y > y))
                && x < ((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X)
                inside = !inside;
            first = second;
        }
        return inside;
    }

    private static bool DiagonalIntersects(
        WorkVertex a,
        WorkVertex b,
        int previousIndex,
        int nextIndex,
        int head,
        int activeCount,
        int[] next,
        IReadOnlyList<WorkVertex> polygon)
    {
        int edgeStart = head;
        for (int i = 0; i < activeCount; i++)
        {
            int edgeEnd = next[edgeStart];
            if (edgeStart == previousIndex || edgeStart == nextIndex
                || edgeEnd == previousIndex || edgeEnd == nextIndex)
            {
                edgeStart = edgeEnd;
                continue;
            }
            WorkVertex first = polygon[edgeStart];
            WorkVertex second = polygon[edgeEnd];
            if (SamePosition(first, a.X, a.Y) || SamePosition(first, b.X, b.Y)
                || SamePosition(second, a.X, a.Y) || SamePosition(second, b.X, b.Y))
            {
                edgeStart = edgeEnd;
                continue;
            }
            if (Math.Max(a.X, b.X) < Math.Min(first.X, second.X)
                || Math.Min(a.X, b.X) > Math.Max(first.X, second.X)
                || Math.Max(a.Y, b.Y) < Math.Min(first.Y, second.Y)
                || Math.Min(a.Y, b.Y) > Math.Max(first.Y, second.Y))
            {
                edgeStart = edgeEnd;
                continue;
            }
            if (SegmentsIntersect(a.X, a.Y, b.X, b.Y, first.X, first.Y, second.X, second.Y))
                return true;
            edgeStart = edgeEnd;
        }
        return false;
    }

    private static bool RingsIntersect(IReadOnlyList<WorkVertex> first, IReadOnlyList<WorkVertex> second)
    {
        for (int i = 0; i < first.Count; i++)
        {
            WorkVertex a = first[i];
            WorkVertex b = first[(i + 1) % first.Count];
            for (int j = 0; j < second.Count; j++)
            {
                WorkVertex c = second[j];
                WorkVertex d = second[(j + 1) % second.Count];
                if (SegmentsIntersect(a.X, a.Y, b.X, b.Y, c.X, c.Y, d.X, d.Y))
                    return true;
            }
        }
        return false;
    }

    private static bool SegmentsIntersect(
        double ax,
        double ay,
        double bx,
        double by,
        double cx,
        double cy,
        double dx,
        double dy)
    {
        double abc = SignedArea(ax, ay, bx, by, cx, cy);
        double abd = SignedArea(ax, ay, bx, by, dx, dy);
        double cda = SignedArea(cx, cy, dx, dy, ax, ay);
        double cdb = SignedArea(cx, cy, dx, dy, bx, by);
        if (abc == 0 && OnSegment(ax, ay, bx, by, cx, cy)) return true;
        if (abd == 0 && OnSegment(ax, ay, bx, by, dx, dy)) return true;
        if (cda == 0 && OnSegment(cx, cy, dx, dy, ax, ay)) return true;
        if (cdb == 0 && OnSegment(cx, cy, dx, dy, bx, by)) return true;
        return (abc > 0) != (abd > 0) && (cda > 0) != (cdb > 0);
    }

    private sealed class EarZOrderIndex
    {
        private readonly MortonVertex[] _vertices;
        private readonly double _minimumX;
        private readonly double _minimumY;
        private readonly double _maximumX;
        private readonly double _maximumY;

        internal EarZOrderIndex(IReadOnlyList<WorkVertex> polygon)
        {
            _minimumX = polygon.Min(static vertex => vertex.X);
            _minimumY = polygon.Min(static vertex => vertex.Y);
            _maximumX = polygon.Max(static vertex => vertex.X);
            _maximumY = polygon.Max(static vertex => vertex.Y);
            _vertices = new MortonVertex[polygon.Count];
            for (int i = 0; i < polygon.Count; i++)
                _vertices[i] = new MortonVertex(GetCode(polygon[i].X, polygon[i].Y), i);
            Array.Sort(_vertices, static (first, second) =>
            {
                int comparison = first.Code.CompareTo(second.Code);
                return comparison != 0 ? comparison : first.Index.CompareTo(second.Index);
            });
        }

        internal bool ContainsInteriorVertex(
            WorkVertex a,
            WorkVertex b,
            WorkVertex c,
            int previousIndex,
            int currentIndex,
            int nextIndex,
            bool[] active,
            IReadOnlyList<WorkVertex> polygon)
        {
            double minimumX = Math.Min(a.X, Math.Min(b.X, c.X));
            double minimumY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
            double maximumX = Math.Max(a.X, Math.Max(b.X, c.X));
            double maximumY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
            int start = LowerBound(GetCode(minimumX, minimumY));
            int end = UpperBound(GetCode(maximumX, maximumY));
            for (int position = start; position < end; position++)
            {
                int index = _vertices[position].Index;
                if (!active[index] || index == previousIndex || index == currentIndex || index == nextIndex)
                    continue;
                WorkVertex point = polygon[index];
                if (SamePosition(point, a.X, a.Y) || SamePosition(point, b.X, b.Y) || SamePosition(point, c.X, c.Y))
                    continue;
                if (PointInTriangle(point, a, b, c))
                    return true;
            }
            return false;
        }

        private ulong GetCode(double x, double y)
            => Interleave(Normalise(x, _minimumX, _maximumX), Normalise(y, _minimumY, _maximumY));

        private static uint Normalise(double value, double minimum, double maximum)
        {
            if (maximum <= minimum)
                return 0;
            double unit = Math.Clamp((value - minimum) / (maximum - minimum), 0, 1);
            return (uint)Math.Floor(unit * uint.MaxValue);
        }

        private static ulong Interleave(uint x, uint y)
            => (SpreadBits(x) << 1) | SpreadBits(y);

        private static ulong SpreadBits(uint value)
        {
            ulong bits = value;
            bits = (bits | (bits << 16)) & 0x0000FFFF0000FFFFUL;
            bits = (bits | (bits << 8)) & 0x00FF00FF00FF00FFUL;
            bits = (bits | (bits << 4)) & 0x0F0F0F0F0F0F0F0FUL;
            bits = (bits | (bits << 2)) & 0x3333333333333333UL;
            bits = (bits | (bits << 1)) & 0x5555555555555555UL;
            return bits;
        }

        private int LowerBound(ulong code)
        {
            int minimum = 0;
            int maximum = _vertices.Length;
            while (minimum < maximum)
            {
                int middle = minimum + ((maximum - minimum) / 2);
                if (_vertices[middle].Code < code)
                    minimum = middle + 1;
                else
                    maximum = middle;
            }
            return minimum;
        }

        private int UpperBound(ulong code)
        {
            int minimum = 0;
            int maximum = _vertices.Length;
            while (minimum < maximum)
            {
                int middle = minimum + ((maximum - minimum) / 2);
                if (_vertices[middle].Code <= code)
                    minimum = middle + 1;
                else
                    maximum = middle;
            }
            return minimum;
        }

        private readonly record struct MortonVertex(ulong Code, int Index);
    }

    private readonly record struct BridgeCandidate(double DistanceSquared, double X, double Y, int Index);
}
