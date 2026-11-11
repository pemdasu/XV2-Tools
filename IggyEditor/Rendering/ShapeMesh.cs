using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Xv2CoreLib.Iggy;

namespace IggyEditor.Rendering
{
    /// <summary>Triangles for one fill or line style of a shape, in shape pixels.</summary>
    public class FillMesh
    {
        public IggyFillStyle Style { get; set; }
        //Morph shapes mix the start and end values by the place ratio
        public uint ColorRgba { get; set; }
        public IggyMatrix FillMatrix { get; set; }
        public Vector2[] Triangles { get; set; }
    }

    /// <summary>
    /// Builds triangles from the SWF edge paths of a shape. Iggy does this at run time (swf_draw_triangulate.c).
    /// Each fill is filled with the even-odd rule over every edge that has the fill on one side, so the
    /// edges do not need to be joined into closed paths first.
    /// </summary>
    public static class ShapeMesh
    {
        private const float CURVE_STEP = 2f;
        private const int MAX_CURVE_SEGMENTS = 24;

        private struct Edge
        {
            public int SubShape;
            public Vector2 From, Control, To;
            public bool Curve;
            public ushort Fill0, Fill1, Line;
        }

        public static List<FillMesh> Build(IggyShape shape, float morph)
        {
            List<Edge> edges = GetEdges(shape.SubShapes);

            if (shape.EndSubShapes != null)
            {
                List<Edge> endEdges = GetEdges(shape.EndSubShapes);

                if (endEdges.Count == edges.Count)
                {
                    for (int i = 0; i < edges.Count; i++)
                        edges[i] = Mix(edges[i], endEdges[i], morph);
                }
            }

            var result = new List<FillMesh>();
            var edgesBySubShape = edges.ToLookup(edge => edge.SubShape);

            for (int sub = 0; sub < shape.SubShapes.Count; sub++)
            {
                IggySubShape subShape = shape.SubShapes[sub];
                var fillSegments = new Dictionary<int, List<(Vector2 A, Vector2 B)>>();
                var lineSegments = new Dictionary<int, List<(Vector2 A, Vector2 B)>>();

                foreach (Edge edge in edgesBySubShape[sub])
                {
                    List<(Vector2 A, Vector2 B)> segments = Flatten(edge);

                    //An edge with the same fill on both sides is inside the fill and cancels out.
                    if (edge.Fill0 != edge.Fill1)
                    {
                        AddSegments(fillSegments, edge.Fill0, segments);
                        AddSegments(fillSegments, edge.Fill1, segments);
                    }

                    AddSegments(lineSegments, edge.Line, segments);
                }

                foreach (var fill in fillSegments.OrderBy(fill => fill.Key))
                {
                    if (subShape.Fills == null || fill.Key > subShape.Fills.Count)
                        continue;

                    result.Add(CreateMesh(subShape.Fills[fill.Key - 1], morph, FillEvenOdd(fill.Value)));
                }

                foreach (var line in lineSegments.OrderBy(line => line.Key))
                {
                    if (subShape.Lines == null || line.Key > subShape.Lines.Count)
                        continue;

                    IggyLineStyle style = subShape.Lines[line.Key - 1];
                    float width = shape.EndSubShapes != null ? MathHelper.Lerp(style.Width, style.EndWidth, morph) : style.Width;
                    result.Add(CreateMesh(style, morph, Stroke(line.Value, width)));
                }
            }

            return result;
        }

        private static FillMesh CreateMesh(IggyFillStyle style, float morph, Vector2[] triangles)
        {
            return new FillMesh()
            {
                Style = style,
                ColorRgba = morph > 0 ? MixColor(style.ColorRgba, style.EndColorRgba, morph) : style.ColorRgba,
                FillMatrix = morph > 0 ? MixMatrix(style.Matrix, style.EndMatrix, morph) : style.Matrix,
                Triangles = triangles
            };
        }

        private static void AddSegments(Dictionary<int, List<(Vector2 A, Vector2 B)>> styles, int style, List<(Vector2 A, Vector2 B)> segments)
        {
            if (style == 0)
                return;

            if (!styles.TryGetValue(style, out var list))
                styles[style] = list = new List<(Vector2 A, Vector2 B)>();

            list.AddRange(segments);
        }

        /// <summary>Path edges in order. The styles of a MoveTo are not used: it keeps the styles from before its style change.</summary>
        private static List<Edge> GetEdges(List<IggySubShape> subShapes)
        {
            var result = new List<Edge>();

            for (int sub = 0; sub < subShapes.Count; sub++)
            {
                Vector2 pen = Vector2.Zero;

                foreach (IggyVertex vertex in subShapes[sub].Vertices)
                {
                    var to = new Vector2(vertex.X, vertex.Y);

                    if (vertex.Type != IggyVertexType.MoveTo)
                    {
                        bool curve = vertex.Type == IggyVertexType.CurveTo;
                        result.Add(new Edge()
                        {
                            SubShape = sub,
                            From = pen,
                            To = to,
                            Curve = curve,
                            Control = curve ? new Vector2(vertex.ControlX, vertex.ControlY) : (pen + to) / 2,
                            Fill0 = vertex.Fill0,
                            Fill1 = vertex.Fill1,
                            Line = vertex.Line
                        });
                    }

                    pen = to;
                }
            }

            return result;
        }

        private static Edge Mix(Edge start, Edge end, float morph)
        {
            start.From = Vector2.Lerp(start.From, end.From, morph);
            start.Control = Vector2.Lerp(start.Control, end.Control, morph);
            start.To = Vector2.Lerp(start.To, end.To, morph);
            start.Curve |= end.Curve;
            return start;
        }

        private static List<(Vector2 A, Vector2 B)> Flatten(Edge edge)
        {
            var result = new List<(Vector2 A, Vector2 B)>();

            if (!edge.Curve)
            {
                result.Add((edge.From, edge.To));
                return result;
            }

            float length = Vector2.Distance(edge.From, edge.Control) + Vector2.Distance(edge.Control, edge.To);
            int count = Math.Max(2, Math.Min(MAX_CURVE_SEGMENTS, (int)Math.Ceiling(length / CURVE_STEP)));
            Vector2 previous = edge.From;

            for (int i = 1; i <= count; i++)
            {
                float t = i / (float)count;
                float u = 1 - t;
                Vector2 point = u * u * edge.From + 2 * u * t * edge.Control + t * t * edge.To;
                result.Add((previous, point));
                previous = point;
            }

            return result;
        }

        /// <summary>
        /// Even-odd fill: cut the shape into horizontal bands at every vertex Y, then pair the edges that cross each band.
        /// </summary>
        //Edges that cross inside a band are paired by their middle X only
        private static Vector2[] FillEvenOdd(List<(Vector2 A, Vector2 B)> segments)
        {
            float[] ys = segments.SelectMany(segment => new[] { segment.A.Y, segment.B.Y }).Distinct().OrderBy(y => y).ToArray();
            var result = new List<Vector2>();
            var crossing = new List<(float Top, float Bottom, float Middle)>();

            for (int i = 0; i + 1 < ys.Length; i++)
            {
                float top = ys[i];
                float bottom = ys[i + 1];
                crossing.Clear();

                foreach (var segment in segments)
                {
                    if (Math.Min(segment.A.Y, segment.B.Y) > top || Math.Max(segment.A.Y, segment.B.Y) < bottom || segment.A.Y == segment.B.Y)
                        continue;

                    crossing.Add((XAt(segment, top), XAt(segment, bottom), XAt(segment, (top + bottom) / 2)));
                }

                crossing.Sort((a, b) => a.Middle.CompareTo(b.Middle));

                for (int j = 0; j + 1 < crossing.Count; j += 2)
                {
                    var left = crossing[j];
                    var right = crossing[j + 1];
                    result.Add(new Vector2(left.Top, top));
                    result.Add(new Vector2(right.Top, top));
                    result.Add(new Vector2(right.Bottom, bottom));
                    result.Add(new Vector2(left.Top, top));
                    result.Add(new Vector2(right.Bottom, bottom));
                    result.Add(new Vector2(left.Bottom, bottom));
                }
            }

            return result.ToArray();
        }

        private static float XAt((Vector2 A, Vector2 B) segment, float y)
        {
            return segment.A.X + (y - segment.A.Y) * (segment.B.X - segment.A.X) / (segment.B.Y - segment.A.Y);
        }

        //Line joins and caps are not drawn
        private static Vector2[] Stroke(List<(Vector2 A, Vector2 B)> segments, float width)
        {
            float half = Math.Max(width, 1f) / 2;
            var result = new List<Vector2>();

            foreach (var segment in segments)
            {
                Vector2 direction = segment.B - segment.A;

                if (direction.LengthSquared() == 0)
                    continue;

                direction.Normalize();
                var normal = new Vector2(-direction.Y, direction.X) * half;
                result.AddRange(new[] { segment.A + normal, segment.B + normal, segment.B - normal, segment.A + normal, segment.B - normal, segment.A - normal });
            }

            return result.ToArray();
        }

        private static uint MixColor(uint start, uint end, float morph)
        {
            uint result = 0;

            for (int shift = 0; shift < 32; shift += 8)
                result |= (uint)Math.Round(MathHelper.Lerp((start >> shift) & 0xFF, (end >> shift) & 0xFF, morph)) << shift;

            return result;
        }

        private static IggyMatrix MixMatrix(IggyMatrix start, IggyMatrix end, float morph)
        {
            return new IggyMatrix()
            {
                A = MathHelper.Lerp(start.A, end.A, morph),
                B = MathHelper.Lerp(start.B, end.B, morph),
                C = MathHelper.Lerp(start.C, end.C, morph),
                D = MathHelper.Lerp(start.D, end.D, morph),
                Tx = MathHelper.Lerp(start.Tx, end.Tx, morph),
                Ty = MathHelper.Lerp(start.Ty, end.Ty, morph)
            };
        }
    }
}
