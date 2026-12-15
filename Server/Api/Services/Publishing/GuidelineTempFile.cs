// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// A local copy of a guideline file, read at any position without holding it in memory. Deleted
/// when disposed (and by the operating system if the process ends first).
/// </summary>
public sealed class GuidelineTempFile : IDisposable
{
	private const int CopyBufferSize = 128 * 1024;

	private GuidelineTempFile(string path, SafeFileHandle handle, long length)
	{
		Path = path;
		Handle = handle;
		Length = length;
	}

	/// <summary>Where the file is; for tests.</summary>
	internal string Path { get; }

	/// <summary>The open file.</summary>
	internal SafeFileHandle Handle { get; }

	/// <summary>The size of the file in bytes.</summary>
	public long Length { get; }

	/// <summary>Copies <paramref name="source"/> into a new temporary file.</summary>
	/// <param name="source">The guideline file, read once from its current position.</param>
	/// <param name="ct">A cancellation token.</param>
	public static async Task<GuidelineTempFile> CopyAsync(Stream source, CancellationToken ct)
	{
		var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"guideline-{Guid.NewGuid():N}.json");
		var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
			FileOptions.DeleteOnClose | FileOptions.Asynchronous);
		var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
		try
		{
			long length = 0;
			int read;
			while ((read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), ct)) > 0)
			{
				await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), length, ct);
				length += read;
			}
			return new GuidelineTempFile(path, handle, length);
		}
		catch
		{
			handle.Dispose();
			throw;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}

	/// <summary>Reads up to <paramref name="buffer"/>'s length from <paramref name="offset"/>; fewer bytes only at the end of the file.</summary>
	internal int Read(Span<byte> buffer, long offset)
	{
		var total = 0;
		while (total < buffer.Length)
		{
			var read = RandomAccess.Read(Handle, buffer[total..], offset + total);
			if (read == 0)
				break;
			total += read;
		}
		return total;
	}

	/// <summary>A seekable read-only stream over the file; disposing it leaves the file open.</summary>
	public Stream OpenRead() => new ReadStream(this);

	/// <inheritdoc />
	public void Dispose() => Handle.Dispose();

	private sealed class ReadStream(GuidelineTempFile file) : Stream
	{
		private long _position;

		public override bool CanRead => true;
		public override bool CanSeek => true;
		public override bool CanWrite => false;
		public override long Length => file.Length;

		public override long Position
		{
			get => _position;
			set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
		}

		public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

		public override int Read(Span<byte> buffer)
		{
			var read = RandomAccess.Read(file.Handle, buffer, _position);
			_position += read;
			return read;
		}

		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			var read = await RandomAccess.ReadAsync(file.Handle, buffer, _position, cancellationToken);
			_position += read;
			return read;
		}

		public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
			ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

		public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
		{
			SeekOrigin.Begin => offset,
			SeekOrigin.Current => _position + offset,
			_ => file.Length + offset,
		};

		public override void Flush()
		{
		}

		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}
}
