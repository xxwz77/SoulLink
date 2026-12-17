using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Clean pages of one verified snapshot are shared by Windows across workers.
// Never discover an index from the directory. Require the bound job digest.
internal sealed class MappedCells : IDisposable
{
    internal const string Name = "Teyvat_0_2048_SIFT.cells";
    private const int Width = (22*2048+MapPack.Cell-1)/MapPack.Cell;
    private const int Height = (19*2048+MapPack.Cell-1)/MapPack.Cell;
    private const int Header = (Width*Height+1)*4;
    private readonly MemoryMappedViewAccessor view;

    internal MappedCells()
    {
        using var input = ExecutionData.OpenMap(Name, Header + 1_500_000L * MapPack.Stride);
        long length = input.Length;
        using var map = MemoryMappedFile.CreateFromFile(input, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, true);
        view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        try
        {
            if (length <= Header || view.ReadInt32(0) != 0 ||
                Header + (long)view.ReadInt32(Header-4) * MapPack.Stride != length)
                throw new InvalidDataException("地图分格索引无效。");
        }
        catch { view.Dispose(); throw; }
    }

    // Seven contiguous runs, in exactly the same order as Neighborhood.
    internal unsafe int Window((int X,int Y) center, Point2f[]? points = null, Mat? descriptors = null)
    {
        int first = Math.Max(0, center.X-3), end = Math.Min(Width, center.X+4);
        if (first >= end) return 0;
        byte* ptr = null;
        var handle = view.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref ptr);
        try
        {
            var data = new ReadOnlySpan<byte>(ptr, checked((int)view.Capacity));
            int count = 0;
            for (int y = Math.Max(0,center.Y-3); y <= Math.Min(Height-1,center.Y+3); y++)
            {
                int start = BinaryPrimitives.ReadInt32LittleEndian(data[((y*Width+first)*4)..]);
                int stop = BinaryPrimitives.ReadInt32LittleEndian(data[((y*Width+end)*4)..]);
                if (start < 0 || stop < start || stop > (data.Length-Header)/MapPack.Stride)
                    throw new InvalidDataException("地图分格范围无效。");
                if (points == null) { count += stop-start; continue; }
                for (int i=start; i<stop; i++)
                {
                    var row = data.Slice(Header+i*MapPack.Stride, MapPack.Stride);
                    var pt = new Point2f(BinaryPrimitives.ReadSingleLittleEndian(row), BinaryPrimitives.ReadSingleLittleEndian(row[4..]));
                    var cell = MapPack.CellAt(pt);
                    if (cell.Y != y || cell.X < first || cell.X >= end) throw new InvalidDataException("地图分格坐标无效。");
                    points[count] = pt;
                    row[8..].CopyTo(new Span<byte>(descriptors!.Ptr(count++).ToPointer(),128));
                }
            }
            return count;
        }
        finally { handle.ReleasePointer(); }
    }

    public void Dispose() => view.Dispose();
}
