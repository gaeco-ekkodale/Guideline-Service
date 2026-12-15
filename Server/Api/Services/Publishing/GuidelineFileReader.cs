// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using GuidelineModelIO;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// Reads a guideline file for checking and publishing: copied to a temporary file, then read with
/// <see cref="StreamedGuideline"/>, which holds no object graph. A file it does not cover is read
/// with Guideline.Model (<see cref="ModelGuideline"/>), which holds the whole guideline in memory.
/// </summary>
/// <param name="readerWriter">Guideline.Model's reader, for the files the streamed reading does not cover.</param>
/// <param name="logger">The logger.</param>
public sealed class GuidelineFileReader(GuidelineReaderWriter readerWriter, ILogger<GuidelineFileReader>? logger = null)
{
	private readonly ILogger _logger = logger ?? NullLogger<GuidelineFileReader>.Instance;

	/// <summary>Reads a guideline file.</summary>
	/// <param name="source">The file, read once from its current position.</param>
	/// <param name="ct">A cancellation token.</param>
	/// <returns>The guideline, or <c>null</c> if Guideline.Model reads none from the file; dispose it.</returns>
	/// <exception cref="Exception">The file cannot be read as a guideline (as Guideline.Model throws it).</exception>
	public async Task<ParsedGuideline?> ReadAsync(Stream source, CancellationToken ct)
	{
		var file = await GuidelineTempFile.CopyAsync(source, ct);
		try
		{
			// Mostly file reads; kept off the request thread.
			return await Task.Run(() => StreamedGuideline.Read(file, ct), ct);
		}
		catch (OperationCanceledException)
		{
			file.Dispose();
			throw;
		}
		catch (Exception ex)
		{
			_logger.LogWarning("Reading the guideline file ({Size} bytes) with Guideline.Model, which holds all of it in memory: {Reason}",
				file.Length, ex is GuidelineNotStreamableException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
		}

		try
		{
			var model = await GuidelineIds.ReadAsync(
				() => Task.FromResult(file.OpenRead()),
				stream => readerWriter.GetGuidelineFromStreamAsync(stream, cancellationToken: ct),
				ct);
			return model is null ? null : new ModelGuideline(model);
		}
		finally
		{
			file.Dispose();
		}
	}
}
