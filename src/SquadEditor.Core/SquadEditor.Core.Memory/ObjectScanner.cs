using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SquadEditor.Core.Memory;

/// <summary>Finds heap objects by their vtable pointer.</summary>
public static class ObjectScanner
{
	private const int ChunkSize = 512 * 1024;
	private const int PageFallbackSize = 4096;

	public static IReadOnlyList<ulong> FindObjects(IMemory memory, ulong vtable, int maxCount)
	{
		IReadOnlyList<ulong> found = FindObjects(memory, new[] { vtable })[vtable];
		if (found.Count > maxCount)
		{
			throw new MemoryAccessException(vtable, 8, $"Found {found.Count} objects, more than the layout's maxCount {maxCount}.");
		}
		return found;
	}

	/// <summary>One pass over memory for several vtables at once, with 4 KB page fallback so a single unreadable page never drops an entire region.</summary>
	public static Dictionary<ulong, IReadOnlyList<ulong>> FindObjects(IMemory memory, IReadOnlyCollection<ulong> vtables)
	{
		var chunks = new List<(ulong Start, int Length)>();
		foreach (MemoryRegion region in memory.GetRegions().Where((MemoryRegion r) => r.IsWritable))
		{
			for (ulong offset = 0; offset < region.Size; offset += ChunkSize)
			{
				chunks.Add((region.Start + offset, (int)Math.Min(ChunkSize, region.Size - offset)));
			}
		}
		var wanted = new HashSet<ulong>(vtables);
		ulong min = wanted.Min(), max = wanted.Max();
		var found = vtables.Distinct().ToDictionary(v => v, _ => new List<ulong>());
		object gate = new object();
		Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(4, Environment.ProcessorCount) }, chunk =>
		{
			var local = new List<(ulong Vtable, ulong Address)>();
			byte[] buffer = new byte[chunk.Length];
			if (memory.TryRead(chunk.Start, buffer))
			{
				ScanSpan(buffer, chunk.Start, min, max, wanted, local);
			}
			else
			{
				// Fallback to 4 KB pages so a transient guard/uncommitted page never hides players on neighboring pages.
				byte[] pageBuf = new byte[PageFallbackSize];
				for (int off = 0; off < chunk.Length; off += PageFallbackSize)
				{
					int len = Math.Min(PageFallbackSize, chunk.Length - off);
					Span<byte> slice = pageBuf.AsSpan(0, len);
					if (memory.TryRead(chunk.Start + (ulong)off, slice))
					{
						ScanSpan(slice, chunk.Start + (ulong)off, min, max, wanted, local);
					}
				}
			}
			if (local.Count > 0)
			{
				lock (gate)
				{
					foreach (var (v, a) in local)
					{
						found[v].Add(a);
					}
				}
			}
		});
		var result = new Dictionary<ulong, IReadOnlyList<ulong>>();
		foreach (var (v, list) in found)
		{
			list.Sort();
			result[v] = list;
		}
		return result;
	}

	private static void ScanSpan(ReadOnlySpan<byte> bytes, ulong baseAddr, ulong min, ulong max, HashSet<ulong> wanted, List<(ulong Vtable, ulong Address)> local)
	{
		ReadOnlySpan<ulong> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(bytes);
		for (int i = 0; i < words.Length; i++)
		{
			ulong w = words[i];
			if (w >= min && w <= max && wanted.Contains(w))
			{
				local.Add((w, baseAddr + (ulong)i * 8));
			}
		}
	}
}
