using System.Buffers.Binary;
using System.Collections.Frozen;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using MessagePack;

namespace SETBoard.Board;

/// <summary>UInk 1.1 导出器（核心级 + 基础级）。</summary>
public static class UinkSerializer
{
    private const uint UINK_VERSION = 11;

    /// <summary>将 BoardDocument 导出为 UInk 主文件字节数组。</summary>
    public static byte[] Save(BoardDocument document)
    {
        var parts = new List<byte[]>();

        // Header (array format: [type, version, guid, deviceNum, workspaceNum, pageNum, time])
        var headerArr = new object[]
        {
            0u,                          // type
            UINK_VERSION,                // version
            Guid.NewGuid().ToString("D"),// guid
            document.Pages.Count > 0 ? 1u : 0u, // deviceNum
            document.Pages.Count > 0 ? 1u : 0u, // workspaceNum
            (uint)document.Pages.Count,  // pageNum
            (ulong)(DateTimeOffset.UtcNow.ToUnixTimeSeconds()), // time
        };
        parts.Add(MessagePackSerializer.Serialize(headerArr));

        // Header Extension（单例 Device + Workspace）
        var hextGuid = Guid.NewGuid().ToByteArray();
        var deviceGuid = Guid.NewGuid().ToByteArray();
        var workspaceGuid = Guid.NewGuid().ToByteArray();

        var devBytes = EncodeDevice(deviceGuid, hextGuid);
        var wsBytes = EncodeWorkspace(workspaceGuid, deviceGuid, hextGuid);
        parts.Add(devBytes);
        parts.Add(wsBytes);

        // Canvas + blocks per page
        for (int pi = 0; pi < document.Pages.Count; pi++)
        {
            var page = document.Pages[pi];
            var canvasGuid = Guid.NewGuid().ToByteArray();
            var canvas = CreateCanvas(pi, canvasGuid, deviceGuid, workspaceGuid);
            parts.Add(MessagePackSerializer.Serialize(canvas));

            uint contentId = 0;
            foreach (var item in page.Items)
            {
                byte[]? block = EncodeItem(item, contentId);
                if (block is not null)
                {
                    parts.Add(block);
                    contentId++;
                }
            }
        }

        return Combine(parts);
    }

    // ── Header Extension ──────────────────────────────────────
    private static byte[] EncodeDevice(byte[] deviceGuid, byte[] hextGuid) =>
        MessagePackSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = 1,
            ["guid"] = deviceGuid,
            ["hextGuid"] = hextGuid,
            ["width"] = 1920,
            ["height"] = 1080,
        });

    private static byte[] EncodeWorkspace(byte[] wsGuid, byte[] deviceGuid, byte[] hextGuid) =>
        MessagePackSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = 1,
            ["guid"] = wsGuid,
            ["hextGuid"] = hextGuid,
            ["workspaceType"] = 0, // 0=白板
            ["deviceGuid"] = deviceGuid,
        });

    // ── Canvas ────────────────────────────────────────────────
    private static Dictionary<string, object> CreateCanvas(int pageIndex, byte[] canvasGuid, byte[] deviceGuid, byte[] workspaceGuid)
    {
        var bgCol = Color.FromUInt32(0xFF0C1B24);
        var bgHex = $"{bgCol.R:X2}{bgCol.G:X2}{bgCol.B:X2}";
        return new Dictionary<string, object>
        {
            ["type"] = 2,
            ["guid"] = canvasGuid,
            ["pageIndex"] = (uint)pageIndex,
            ["pageNumber"] = (uint)(pageIndex + 1),
            ["layerIndex"] = 0u,
            ["deviceGuid"] = deviceGuid,
            ["workspaceGuid"] = workspaceGuid,
            ["background"] = $"#{bgHex}",
        };
    }

    // ── Item → UInk block ─────────────────────────────────────
    private static byte[]? EncodeItem(BoardItem item, uint contentId)
    {
        return item switch
        {
            InkStroke ink => EncodeInk(ink, contentId),
            ShapeItem shape => EncodeShape(shape, contentId),
            ImageItem image => EncodeMedia(image, contentId),
            // FunctionItem / SolidItem 不属于 UInk 标准块，跳过
            _ => null,
        };
    }

    // ── Ink block (type=3) ────────────────────────────────────
    private static byte[] EncodeInk(InkStroke ink, uint contentId)
    {
        if (ink.Points is null || ink.Points.Count == 0) return null!;

        var points = new List<object>();
        double prevX = 0, prevY = 0;
        double width = Math.Max(0.5, Math.Min(ink.Width, 100));
        for (int i = 0; i < ink.Points.Count; i++)
        {
            var pt = ink.Points[i];
            double dx = pt.X - prevX;
            double dy = pt.Y - prevY;

            if (i == 0)
            {
                // 首点：绝对坐标
                points.Add(new Dictionary<string, object>
                {
                    ["x"] = Math.Round(pt.X, 4),
                    ["y"] = Math.Round(pt.Y, 4),
                    ["width"] = width,
                });
            }
            else
            {
                // 后续点：相对位移（float）
                points.Add(new Dictionary<string, object>
                {
                    ["x"] = (float)Math.Round(dx, 4),
                    ["y"] = (float)Math.Round(dy, 4),
                    ["width"] = (float)width,
                });
            }

            prevX = pt.X;
            prevY = pt.Y;
        }

        var color = Color.FromUInt32(ink.Color);
        uint rgb = ((uint)color.R << 16) | ((uint)color.G << 8) | (uint)color.B;

        return MessagePackSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = 3,
            ["contentId"] = contentId,
            ["undoId"] = contentId, // 基础级：逐笔分组
            ["inkType"] = (uint)(ink.Highlighter ? 1 : 0), // 0=Pen, 1=Highlighter
            ["color"] = new Dictionary<string, object>
            {
                ["fallback"] = rgb,
            },
            ["opacity"] = (float)(color.A / 255.0),
            ["points"] = points.ToArray(),
        });
    }

    // ── Shape block (type=5) ──────────────────────────────────
    private static byte[] EncodeShape(ShapeItem shape, uint contentId)
    {
        var rect = shape.Rect;
        double cx = rect.X + rect.Width / 2;
        double cy = rect.Y + rect.Height / 2;
        double w = rect.Width;
        double h = rect.Height;

        // ShapeKind → UInk shapeType
        int shapeType = shape.Kind switch
        {
            ShapeKind.Line => 0,
            ShapeKind.Arrow => 1,
            ShapeKind.Rectangle => 2,
            ShapeKind.Ellipse => 4,
            ShapeKind.Triangle => 6, // polygon
            _ => 2, // default to rect
        };

        var points = new List<object>();
        if (shapeType == 0 || shapeType == 1) // Line / Arrow
        {
            points.Add(new Dictionary<string, object>
            {
                ["x"] = (float)Math.Round(rect.X, 4),
                ["y"] = (float)Math.Round(rect.Y, 4),
            });
            points.Add(new Dictionary<string, object>
            {
                ["x"] = (float)Math.Round(rect.Right, 4),
                ["y"] = (float)Math.Round(rect.Bottom, 4),
            });
        }

        var color = Color.FromUInt32(shape.Color);
        uint rgb = ((uint)color.R << 16) | ((uint)color.G << 8) | (uint)color.B;

        return MessagePackSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = 5,
            ["contentId"] = contentId,
            ["undoId"] = contentId,
            ["shapeType"] = (uint)shapeType,
            ["object"] = new Dictionary<string, object>
            {
                ["layerIndex"] = 0u,
            },
            ["geometry"] = new Dictionary<string, object>
            {
                ["points"] = points.Any() ? (object)points.ToArray() : null,
                ["centerX"] = (float)Math.Round(cx, 4),
                ["centerY"] = (float)Math.Round(cy, 4),
                ["width"] = (float)Math.Round(w, 4),
                ["height"] = (float)Math.Round(h, 4),
            },
            ["stroke"] = new Dictionary<string, object>
            {
                ["color"] = new Dictionary<string, object>
                {
                    ["fallback"] = rgb,
                },
                ["width"] = (float)Math.Max(0.5, shape.Width),
            },
            ["fill"] = new Dictionary<string, object>
            {
                ["color"] = new Dictionary<string, object>
                {
                    ["fallback"] = rgb,
                },
            },
        });
    }

    // ── Media block (type=4) ──────────────────────────────────
    private static byte[] EncodeMedia(ImageItem image, uint contentId)
    {
        // 将图片数据转为 base64 嵌入 mediaId
        string mediaId = Convert.ToBase64String(image.Data).Substring(0, Math.Min(32, image.Data.Length));

        return MessagePackSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = 4,
            ["contentId"] = contentId,
            ["undoId"] = contentId,
            ["mediaType"] = 0, // image
            ["mediaId"] = mediaId,
            ["fit"] = 1, // scale to fit bounds
            ["transform"] = new Dictionary<string, object>
            {
                ["centerX"] = (float)Math.Round(image.X + image.Width / 2, 4),
                ["centerY"] = (float)Math.Round(image.Y + image.Height / 2, 4),
                ["scaleX"] = (float)1.0,
                ["scaleY"] = (float)1.0,
                ["rotation"] = (float)0.0,
            },
            ["opacity"] = (float)1.0,
        });
    }

    // ── Helpers ───────────────────────────────────────────────
    private static byte[] Combine(List<byte[]> parts)
    {
        int total = parts.Sum(p => p.Length);
        var result = new byte[total];
        int offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }
}
