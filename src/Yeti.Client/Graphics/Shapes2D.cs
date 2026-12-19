// Shapes and textured quads ported line for line from raylib 6.0's rshapes.c (DrawLineEx, DrawTriangleStrip,
// DrawCircleSector, DrawCircleV, DrawCircleLinesV, DrawRing, DrawRectangle*, DrawRectangleLinesEx; quads mode, as
// SUPPORT_QUADS_DRAW_MODE builds them) and rtextures.c (DrawTexturePro), with the same segment counts, vertex order and
// float operations (D-073, M19 S6). Altered from the original: translated to C#, drawing into Yeti's Batch2D.
//
// Copyright (c) 2013-2026 Ramon Santamaria (@raysan5). zlib/libpng license:
//   This software is provided "as-is", without any express or implied warranty. In no event will the authors be held
//   liable for any damages arising from the use of this software.
//   Permission is granted to anyone to use this software for any purpose, including commercial applications, and to
//   alter it and redistribute it freely, subject to the following restrictions:
//     1. The origin of this software must not be misrepresented; you must not claim that you wrote the original
//        software. If you use this software in a product, an acknowledgment in the product documentation would be
//        appreciated but is not required.
//     2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original
//        software.
//     3. This notice may not be removed or altered from any source distribution.

using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>A texture to draw: the device handle and its size in pixels. Default (no handle) draws nothing.</summary>
/// <param name="Handle">The device texture.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
internal readonly record struct TextureView(GpuTexture Handle, int Width, int Height)
{
    /// <summary>Whether there is a texture to draw (raylib's <c>texture.id &gt; 0</c>).</summary>
    public bool IsValid => !Handle.IsNull;
}

/// <summary>raylib's 2D shapes and <c>DrawTexturePro</c> on <see cref="Batch2D"/>.</summary>
internal static class Shapes2D
{
    private const float SmoothCircleErrorRate = 0.5f; // SMOOTH_CIRCLE_ERROR_RATE
    private const float Pi = MathF.PI;
    private const float Deg2Rad = RlMath.Deg2Rad;

    /// <summary>DrawLineEx: a line of thickness <paramref name="thick"/> as a two-triangle strip.</summary>
    public static void LineEx(Batch2D b, Vector2 startPos, Vector2 endPos, float thick, Color color)
    {
        var delta = new Vector2(endPos.X - startPos.X, endPos.Y - startPos.Y);
        var length = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
        if (length > 0 && thick > 0)
        {
            var scale = thick / (2 * length);
            var radius = new Vector2(-scale * delta.Y, scale * delta.X);
            Span<Vector2> strip =
            [
                new(startPos.X - radius.X, startPos.Y - radius.Y),
                new(startPos.X + radius.X, startPos.Y + radius.Y),
                new(endPos.X - radius.X, endPos.Y - radius.Y),
                new(endPos.X + radius.X, endPos.Y + radius.Y),
            ];
            TriangleStrip(b, strip, color);
        }
    }

    /// <summary>DrawTriangleStrip.</summary>
    public static void TriangleStrip(Batch2D b, ReadOnlySpan<Vector2> points, Color color)
    {
        if (points.Length < 3) return;
        b.BeginPrimitive(Batch2D.Triangles);
        b.SetColor(color);
        for (var i = 2; i < points.Length; i++)
        {
            if (i % 2 == 0)
            {
                b.Vertex2(points[i].X, points[i].Y);
                b.Vertex2(points[i - 2].X, points[i - 2].Y);
                b.Vertex2(points[i - 1].X, points[i - 1].Y);
            }
            else
            {
                b.Vertex2(points[i].X, points[i].Y);
                b.Vertex2(points[i - 1].X, points[i - 1].Y);
                b.Vertex2(points[i - 2].X, points[i - 2].Y);
            }
        }
        b.EndPrimitive();
    }

    /// <summary>DrawCircleV: a 36-segment sector from 0 to 360 degrees.</summary>
    public static void CircleV(Batch2D b, Vector2 center, float radius, Color color) => CircleSector(b, center, radius, 0, 360, 36, color);

    /// <summary>DrawCircleSector (quads: two segments per quad).</summary>
    public static void CircleSector(Batch2D b, Vector2 center, float radius, float startAngle, float endAngle, int segments, Color color)
    {
        if (startAngle == endAngle) return;
        if (radius <= 0.0f) radius = 0.1f;
        if (endAngle < startAngle) (startAngle, endAngle) = (endAngle, startAngle);

        var minSegments = (int)MathF.Ceiling((endAngle - startAngle) / 90);
        if (segments < minSegments)
        {
            var th = MathF.Acos(2 * MathF.Pow(1 - SmoothCircleErrorRate / radius, 2) - 1);
            segments = (int)((endAngle - startAngle) * MathF.Ceiling(2 * Pi / th) / 360);
            if (segments <= 0) segments = minSegments;
        }

        var stepLength = (endAngle - startAngle) / (float)segments;
        var angle = startAngle;

        var shapes = b.Shapes;
        var shapeRect = shapes.Rect;
        float texW = shapes.Width, texH = shapes.Height;
        b.SetTexture(shapes.Texture);
        b.BeginPrimitive(Batch2D.Quads);
        for (var i = 0; i < segments / 2; i++)
        {
            b.SetColor(color);

            b.TexCoord(shapeRect.X / texW, shapeRect.Y / texH);
            b.Vertex2(center.X, center.Y);

            b.TexCoord((shapeRect.X + shapeRect.Width) / texW, shapeRect.Y / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * (angle + stepLength * 2.0f)) * radius, center.Y + MathF.Sin(Deg2Rad * (angle + stepLength * 2.0f)) * radius);

            b.TexCoord((shapeRect.X + shapeRect.Width) / texW, (shapeRect.Y + shapeRect.Height) / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * (angle + stepLength)) * radius, center.Y + MathF.Sin(Deg2Rad * (angle + stepLength)) * radius);

            b.TexCoord(shapeRect.X / texW, (shapeRect.Y + shapeRect.Height) / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * angle) * radius, center.Y + MathF.Sin(Deg2Rad * angle) * radius);

            angle += stepLength * 2.0f;
        }
        if ((uint)segments % 2 == 1)
        {
            b.SetColor(color);

            b.TexCoord(shapeRect.X / texW, shapeRect.Y / texH);
            b.Vertex2(center.X, center.Y);

            b.TexCoord((shapeRect.X + shapeRect.Width) / texW, (shapeRect.Y + shapeRect.Height) / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * (angle + stepLength)) * radius, center.Y + MathF.Sin(Deg2Rad * (angle + stepLength)) * radius);

            b.TexCoord(shapeRect.X / texW, (shapeRect.Y + shapeRect.Height) / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * angle) * radius, center.Y + MathF.Sin(Deg2Rad * angle) * radius);

            b.TexCoord((shapeRect.X + shapeRect.Width) / texW, shapeRect.Y / texH);
            b.Vertex2(center.X, center.Y);
        }
        b.EndPrimitive();
        b.SetTexture(default);
    }

    /// <summary>DrawCircleLinesV: 36 line segments, one per 10 degrees.</summary>
    public static void CircleLinesV(Batch2D b, Vector2 center, float radius, Color color)
    {
        b.BeginPrimitive(Batch2D.Lines);
        b.SetColor(color);
        for (var i = 0; i < 360; i += 10)
        {
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * i) * radius, center.Y + MathF.Sin(Deg2Rad * i) * radius);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * (i + 10)) * radius, center.Y + MathF.Sin(Deg2Rad * (i + 10)) * radius);
        }
        b.EndPrimitive();
    }

    /// <summary>DrawRing (quads, one per segment).</summary>
    public static void Ring(Batch2D b, Vector2 center, float innerRadius, float outerRadius, float startAngle, float endAngle, int segments, Color color)
    {
        if (startAngle == endAngle) return;
        if (outerRadius < innerRadius)
        {
            (outerRadius, innerRadius) = (innerRadius, outerRadius);
            if (outerRadius <= 0.0f) outerRadius = 0.1f;
        }
        if (endAngle < startAngle) (startAngle, endAngle) = (endAngle, startAngle);

        var minSegments = (int)MathF.Ceiling((endAngle - startAngle) / 90);
        if (segments < minSegments)
        {
            var th = MathF.Acos(2 * MathF.Pow(1 - SmoothCircleErrorRate / outerRadius, 2) - 1);
            segments = (int)((endAngle - startAngle) * MathF.Ceiling(2 * Pi / th) / 360);
            if (segments <= 0) segments = minSegments;
        }

        if (innerRadius <= 0.0f)
        {
            CircleSector(b, center, outerRadius, startAngle, endAngle, segments, color);
            return;
        }

        var stepLength = (endAngle - startAngle) / (float)segments;
        var angle = startAngle;

        var shapes = b.Shapes;
        var shapeRect = shapes.Rect;
        float texW = shapes.Width, texH = shapes.Height;
        b.SetTexture(shapes.Texture);
        b.BeginPrimitive(Batch2D.Quads);
        for (var i = 0; i < segments; i++)
        {
            b.SetColor(color);

            b.TexCoord(shapeRect.X / texW, (shapeRect.Y + shapeRect.Height) / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * angle) * outerRadius, center.Y + MathF.Sin(Deg2Rad * angle) * outerRadius);

            b.TexCoord(shapeRect.X / texW, shapeRect.Y / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * angle) * innerRadius, center.Y + MathF.Sin(Deg2Rad * angle) * innerRadius);

            b.TexCoord((shapeRect.X + shapeRect.Width) / texW, shapeRect.Y / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * (angle + stepLength)) * innerRadius, center.Y + MathF.Sin(Deg2Rad * (angle + stepLength)) * innerRadius);

            b.TexCoord((shapeRect.X + shapeRect.Width) / texW, (shapeRect.Y + shapeRect.Height) / texH);
            b.Vertex2(center.X + MathF.Cos(Deg2Rad * (angle + stepLength)) * outerRadius, center.Y + MathF.Sin(Deg2Rad * (angle + stepLength)) * outerRadius);

            angle += stepLength;
        }
        b.EndPrimitive();
        b.SetTexture(default);
    }

    /// <summary>DrawRectangle (integer position and size).</summary>
    public static void Rectangle(Batch2D b, int posX, int posY, int width, int height, Color color) =>
        RectangleV(b, new Vector2(posX, posY), new Vector2(width, height), color);

    /// <summary>DrawRectangleV.</summary>
    public static void RectangleV(Batch2D b, Vector2 position, Vector2 size, Color color) =>
        RectanglePro(b, new Rect(position.X, position.Y, size.X, size.Y), new Vector2(0.0f, 0.0f), 0.0f, color);

    /// <summary>DrawRectangleRec.</summary>
    public static void RectangleRec(Batch2D b, Rect rec, Color color) => RectanglePro(b, rec, new Vector2(0.0f, 0.0f), 0.0f, color);

    /// <summary>DrawRectanglePro: rotated by <paramref name="rotation"/> degrees around <paramref name="origin"/>.</summary>
    public static void RectanglePro(Batch2D b, Rect rec, Vector2 origin, float rotation, Color color)
    {
        Corners(rec.X, rec.Y, rec.Width, rec.Height, origin, rotation, out var topLeft, out var topRight, out var bottomLeft, out var bottomRight);

        var shapes = b.Shapes;
        var shapeRect = shapes.Rect;
        float texW = shapes.Width, texH = shapes.Height;
        b.SetTexture(shapes.Texture);
        b.BeginPrimitive(Batch2D.Quads);

        b.Normal(0.0f, 0.0f, 1.0f);
        b.SetColor(color);

        b.TexCoord(shapeRect.X / texW, shapeRect.Y / texH);
        b.Vertex2(topLeft.X, topLeft.Y);

        b.TexCoord(shapeRect.X / texW, (shapeRect.Y + shapeRect.Height) / texH);
        b.Vertex2(bottomLeft.X, bottomLeft.Y);

        b.TexCoord((shapeRect.X + shapeRect.Width) / texW, (shapeRect.Y + shapeRect.Height) / texH);
        b.Vertex2(bottomRight.X, bottomRight.Y);

        b.TexCoord((shapeRect.X + shapeRect.Width) / texW, shapeRect.Y / texH);
        b.Vertex2(topRight.X, topRight.Y);

        b.EndPrimitive();
        b.SetTexture(default);
    }

    /// <summary>DrawRectangleLinesEx: four rectangles inside <paramref name="rec"/>.</summary>
    public static void RectangleLinesEx(Batch2D b, Rect rec, float lineThick, Color color)
    {
        if (lineThick > rec.Width || lineThick > rec.Height)
        {
            if (rec.Width >= rec.Height) lineThick = rec.Height / 2;
            else if (rec.Width <= rec.Height) lineThick = rec.Width / 2;
        }

        var top = new Rect(rec.X, rec.Y, rec.Width, lineThick);
        var bottom = new Rect(rec.X, rec.Y - lineThick + rec.Height, rec.Width, lineThick);
        var left = new Rect(rec.X, rec.Y + lineThick, lineThick, rec.Height - lineThick * 2.0f);
        var right = new Rect(rec.X - lineThick + rec.Width, rec.Y + lineThick, lineThick, rec.Height - lineThick * 2.0f);

        RectangleRec(b, top, color);
        RectangleRec(b, bottom, color);
        RectangleRec(b, left, color);
        RectangleRec(b, right, color);
    }

    /// <summary>
    /// DrawTexturePro: the <paramref name="source"/> pixels of <paramref name="texture"/> into <paramref name="dest"/>,
    /// rotated by <paramref name="rotation"/> degrees around <paramref name="origin"/>; a negative source width mirrors
    /// it, a negative source height flips it.
    /// </summary>
    public static void TexturePro(Batch2D b, in TextureView texture, Rect source, Rect dest, Vector2 origin, float rotation, Color tint)
    {
        if (!texture.IsValid) return;
        var width = (float)texture.Width;
        var height = (float)texture.Height;

        var flipX = false;
        if (source.Width < 0)
        {
            flipX = true;
            source.Width *= -1;
        }
        if (source.Height < 0) source.Y -= source.Height;
        if (dest.Width < 0) dest.Width *= -1;
        if (dest.Height < 0) dest.Height *= -1;

        Corners(dest.X, dest.Y, dest.Width, dest.Height, origin, rotation, out var topLeft, out var topRight, out var bottomLeft, out var bottomRight);

        b.SetTexture(texture.Handle);
        b.BeginPrimitive(Batch2D.Quads);

        b.SetColor(tint);
        b.Normal(0.0f, 0.0f, 1.0f);

        if (flipX) b.TexCoord((source.X + source.Width) / width, source.Y / height);
        else b.TexCoord(source.X / width, source.Y / height);
        b.Vertex2(topLeft.X, topLeft.Y);

        if (flipX) b.TexCoord((source.X + source.Width) / width, (source.Y + source.Height) / height);
        else b.TexCoord(source.X / width, (source.Y + source.Height) / height);
        b.Vertex2(bottomLeft.X, bottomLeft.Y);

        if (flipX) b.TexCoord(source.X / width, (source.Y + source.Height) / height);
        else b.TexCoord((source.X + source.Width) / width, (source.Y + source.Height) / height);
        b.Vertex2(bottomRight.X, bottomRight.Y);

        if (flipX) b.TexCoord(source.X / width, source.Y / height);
        else b.TexCoord((source.X + source.Width) / width, source.Y / height);
        b.Vertex2(topRight.X, topRight.Y);

        b.EndPrimitive();
        b.SetTexture(default);
    }

    /// <summary>The corners DrawRectanglePro and DrawTexturePro compute (rotation only when it isn't 0).</summary>
    private static void Corners(float recX, float recY, float recWidth, float recHeight, Vector2 origin, float rotation,
        out Vector2 topLeft, out Vector2 topRight, out Vector2 bottomLeft, out Vector2 bottomRight)
    {
        if (rotation == 0.0f)
        {
            var x = recX - origin.X;
            var y = recY - origin.Y;
            topLeft = new Vector2(x, y);
            topRight = new Vector2(x + recWidth, y);
            bottomLeft = new Vector2(x, y + recHeight);
            bottomRight = new Vector2(x + recWidth, y + recHeight);
        }
        else
        {
            var sinRotation = MathF.Sin(rotation * Deg2Rad);
            var cosRotation = MathF.Cos(rotation * Deg2Rad);
            var x = recX;
            var y = recY;
            var dx = -origin.X;
            var dy = -origin.Y;

            topLeft.X = x + dx * cosRotation - dy * sinRotation;
            topLeft.Y = y + dx * sinRotation + dy * cosRotation;

            topRight.X = x + (dx + recWidth) * cosRotation - dy * sinRotation;
            topRight.Y = y + (dx + recWidth) * sinRotation + dy * cosRotation;

            bottomLeft.X = x + dx * cosRotation - (dy + recHeight) * sinRotation;
            bottomLeft.Y = y + dx * sinRotation + (dy + recHeight) * cosRotation;

            bottomRight.X = x + (dx + recWidth) * cosRotation - (dy + recHeight) * sinRotation;
            bottomRight.Y = y + (dx + recWidth) * sinRotation + (dy + recHeight) * cosRotation;
        }
    }
}
