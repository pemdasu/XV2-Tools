using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using IggyEditor.Model;
using Xv2CoreLib.Iggy;

namespace IggyEditor.Rendering
{
    /// <summary>
    /// SWF DefineScalingGrid. When the sprite is scaled, the shapes placed directly in it keep their corners
    /// and edges at their own size and only the middle of the grid stretches. Other children scale as usual.
    /// The shape triangles are cut at the grid lines and moved piece by piece. UVs keep the unmoved positions, so a
    /// bitmap stretches only in the middle too.
    /// </summary>
    public class ScaleGrid
    {
        //Positions are drawn in scaled sprite pixels, so World is the sprite world matrix without its scale
        public Matrix World { get; }

        private readonly IggyRect bounds;
        private readonly IggyRect grid;
        private readonly float scaleX, scaleY;

        private ScaleGrid(Matrix world, IggyRect bounds, IggyRect grid, float scaleX, float scaleY)
        {
            World = Matrix.CreateScale(1 / scaleX, 1 / scaleY, 1) * world;
            this.bounds = bounds;
            this.grid = grid;
            this.scaleX = scaleX;
            this.scaleY = scaleY;
        }

        /// <summary>Null when the sprite is not scaled or places no shapes, so it draws as usual.</summary>
        public static ScaleGrid Create(IggySprite sprite, List<DisplayObject> objects, Matrix world)
        {
            float scaleX = new Vector2(world.M11, world.M12).Length();
            float scaleY = new Vector2(world.M21, world.M22).Length();

            if (!sprite.ScalingGrid.HasValue || scaleX == 0 || scaleY == 0 || (Math.Abs(scaleX - 1) < 0.001f && Math.Abs(scaleY - 1) < 0.001f))
                return null;

            //The grid is placed against the bounds of the shapes in the sprite
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);

            foreach (DisplayObject item in objects)
            {
                if (!(item.CharacterId.HasValue && item.Document.GetRecord(item.CharacterId.Value) is IggyShape shape))
                    continue;

                Matrix child = IggyCanvas.ToXna(item.Matrix);
                IggyRect rect = shape.Bounds;

                foreach (var corner in new[] { new Vector2(rect.XMin, rect.YMin), new Vector2(rect.XMax, rect.YMin), new Vector2(rect.XMin, rect.YMax), new Vector2(rect.XMax, rect.YMax) })
                {
                    Vector2 point = Vector2.Transform(corner, child);
                    min = Vector2.Min(min, point);
                    max = Vector2.Max(max, point);
                }
            }

            if (min.X > max.X)
                return null;

            var bounds = new IggyRect() { XMin = min.X, YMin = min.Y, XMax = max.X, YMax = max.Y };
            return new ScaleGrid(world, bounds, sprite.ScalingGrid.Value, scaleX, scaleY);
        }

        /// <summary>
        /// Cut the triangles (in shape pixels) at the grid lines and move them. Returns the moved positions and, for UVs,
        /// the same points in shape pixels before the move.
        /// </summary>
        public (Vector2[] Positions, Vector2[] UvPositions) Apply(Vector2[] triangles, Matrix child)
        {
            Matrix toShape = Matrix.Invert(child);
            var positions = new List<Vector2>();
            var uvPositions = new List<Vector2>();

            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                var pieces = new List<List<Vector2>>() { new List<Vector2>() { Vector2.Transform(triangles[i], child), Vector2.Transform(triangles[i + 1], child), Vector2.Transform(triangles[i + 2], child) } };
                pieces = Cut(pieces, true, grid.XMin);
                pieces = Cut(pieces, true, grid.XMax);
                pieces = Cut(pieces, false, grid.YMin);
                pieces = Cut(pieces, false, grid.YMax);

                foreach (List<Vector2> piece in pieces)
                {
                    for (int j = 1; j + 1 < piece.Count; j++)
                    {
                        foreach (Vector2 point in new[] { piece[0], piece[j], piece[j + 1] })
                        {
                            positions.Add(new Vector2(Move(point.X, bounds.XMin, grid.XMin, grid.XMax, bounds.XMax, scaleX), Move(point.Y, bounds.YMin, grid.YMin, grid.YMax, bounds.YMax, scaleY)));
                            uvPositions.Add(Vector2.Transform(point, toShape));
                        }
                    }
                }
            }

            return (positions.ToArray(), uvPositions.ToArray());
        }

        /// <summary>Split each convex polygon at the line x = value (or y = value).</summary>
        private static List<List<Vector2>> Cut(List<List<Vector2>> polygons, bool alongX, float value)
        {
            var result = new List<List<Vector2>>();

            foreach (List<Vector2> polygon in polygons)
            {
                var below = new List<Vector2>();
                var above = new List<Vector2>();

                for (int i = 0; i < polygon.Count; i++)
                {
                    Vector2 a = polygon[i];
                    Vector2 b = polygon[(i + 1) % polygon.Count];
                    float sideA = (alongX ? a.X : a.Y) - value;
                    float sideB = (alongX ? b.X : b.Y) - value;

                    (sideA < 0 ? below : above).Add(a);

                    if ((sideA < 0) != (sideB < 0))
                    {
                        Vector2 cross = Vector2.Lerp(a, b, sideA / (sideA - sideB));
                        below.Add(cross);
                        above.Add(cross);
                    }
                }

                if (below.Count >= 3)
                    result.Add(below);
                if (above.Count >= 3)
                    result.Add(above);
            }

            return result;
        }

        /// <summary>
        /// Place one coordinate in the scaled sprite: the parts outside the grid keep their size and the middle takes the
        /// rest. When the scaled size is smaller than the two outer parts, they shrink and the middle is empty.
        /// </summary>
        private static float Move(float value, float boundsMin, float gridMin, float gridMax, float boundsMax, float scale)
        {
            float before = Math.Max(0, gridMin - boundsMin);
            float after = Math.Max(0, boundsMax - gridMax);
            float total = (boundsMax - boundsMin) * scale;
            float outer = before + after > total && before + after > 0 ? total / (before + after) : 1;
            float middle = Math.Max(0, total - (before + after) * outer);
            float middleScale = gridMax > gridMin ? middle / (gridMax - gridMin) : 0;
            float start = boundsMin * scale;

            if (value <= gridMin)
                return start + (value - boundsMin) * outer;
            if (value >= gridMax)
                return start + before * outer + middle + (value - gridMax) * outer;

            return start + before * outer + (value - gridMin) * middleScale;
        }
    }
}
