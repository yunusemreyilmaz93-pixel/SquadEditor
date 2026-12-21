using System;
using System.Collections.Generic;
using SquadEditor.Core.Editing;
using SquadEditor.Core.Memory;
using Xunit;

namespace SquadEditor.Tests;

public sealed class FreezerTests
{
	private sealed class FakeMemory : IMemory, IDisposable
	{
		private readonly byte[] _buf = new byte[4096];
		public bool HasExited => false;
		public IReadOnlyList<MemoryRegion> GetRegions() => Array.Empty<MemoryRegion>();
		public bool TryGetModule(string name, out MemoryRegion region) { region = default!; return false; }
		public bool TryRead(ulong address, Span<byte> buffer)
		{
			if (address + (ulong)buffer.Length > (ulong)_buf.Length) return false;
			_buf.AsSpan((int)address, buffer.Length).CopyTo(buffer);
			return true;
		}
		public bool TryWrite(ulong address, ReadOnlySpan<byte> buffer)
		{
			if (address + (ulong)buffer.Length > (ulong)_buf.Length) return false;
			buffer.CopyTo(_buf.AsSpan((int)address, buffer.Length));
			return true;
		}
		public void Dispose() { }
	}

	[Fact]
	public void SignedFreeze_PreventsBalanceDropToNegative_AndAllowsOrganicGrowth()
	{
		using var mem = new FakeMemory();
		const ulong addr = 64;
		mem.TryWrite(addr, BitConverter.GetBytes(10_000_000)); // +10M balance

		var freezer = new Freezer { AllowIncrease = true };
		int count = freezer.Freeze(mem, entity: 100, label: "Club (Finans)", new[] { (addr, 4, true) });
		Assert.Equal(1, count);

		// Simulate game dropping balance to -5M (0xFFB3B4C0): signed check must restore +10M!
		mem.TryWrite(addr, BitConverter.GetBytes(-5_000_000));
		int restored = freezer.Tick(mem);
		Assert.Equal(1, restored);
		byte[] check = new byte[4];
		mem.TryRead(addr, check);
		Assert.Equal(10_000_000, BitConverter.ToInt32(check));

		// Simulate matchday income raising balance to +25M: AllowIncrease must adopt +25M as new floor!
		mem.TryWrite(addr, BitConverter.GetBytes(25_000_000));
		int tickGrow = freezer.Tick(mem);
		Assert.Equal(0, tickGrow);

		// Now dropping to +12M must restore +25M!
		mem.TryWrite(addr, BitConverter.GetBytes(12_000_000));
		int restored2 = freezer.Tick(mem);
		Assert.Equal(1, restored2);
		mem.TryRead(addr, check);
		Assert.Equal(25_000_000, BitConverter.ToInt32(check));
	}

	[Fact]
	public void UnsignedFreeze_ProtectsAttributeAndAllowsIncrease()
	{
		using var mem = new FakeMemory();
		const ulong addr = 128;
		mem.TryWrite(addr, new byte[] { 80 }); // 16/20 attribute

		var freezer = new Freezer { AllowIncrease = true };
		freezer.Freeze(mem, entity: 200, label: "Player", new[] { (addr, 1) });

		mem.TryWrite(addr, new byte[] { 70 });
		Assert.Equal(1, freezer.Tick(mem));
		byte[] b = new byte[1];
		mem.TryRead(addr, b);
		Assert.Equal(80, b[0]);

		mem.TryWrite(addr, new byte[] { 90 });
		Assert.Equal(0, freezer.Tick(mem));
		mem.TryWrite(addr, new byte[] { 85 });
		Assert.Equal(1, freezer.Tick(mem));
		mem.TryRead(addr, b);
		Assert.Equal(90, b[0]);
	}
}
