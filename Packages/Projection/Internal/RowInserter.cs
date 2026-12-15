// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gaeco.Guideline.Projection.Internal;

/// <summary>
/// Writes untracked <typeparamref name="TRow"/> rows set-based, as the EF model maps them, through the
/// DbContext: one array per column (<c>INSERT … SELECT * FROM unnest(…)</c>), a parameter per column
/// instead of one per value.
/// </summary>
/// <remarks>
/// The arrays are cast to the base store type, so a <c>jsonb</c> column takes JSON text. Rows without a
/// value converter only; the projection's rows have none.
/// </remarks>
internal sealed class RowInserter<TRow> where TRow : class
{
    /// <summary>The most rows one statement writes, so that a statement of an IFC guideline stays small.</summary>
    internal const int RowsPerStatement = 5_000;

    private readonly DbContext _db;
    private readonly IReadOnlyList<(IClrPropertyGetter Getter, Type Type)> _columns;
    private readonly string _insert;
    private readonly string _upsert;

    public RowInserter(DbContext db)
    {
        _db = db;
        var sql = db.GetService<ISqlGenerationHelper>();
        var entity = db.Model.FindEntityType(typeof(TRow))
            ?? throw new InvalidOperationException($"{typeof(TRow).Name} is not mapped; call {nameof(GuidelineProjectionModelBuilderExtensions.ApplyGuidelineProjection)} in OnModelCreating of {db.GetType().Name}.");
        var store = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var properties = entity.GetProperties().ToList();
        _columns = properties.Select(p => (p.GetGetter(), p.ClrType)).ToList();
        string Column(IProperty p) => sql.DelimitIdentifier(p.GetColumnName(store)!);

        var arrays = properties.Select((p, i) => $"{{{i}}}::{((RelationalTypeMapping)p.GetRelationalTypeMapping()).StoreTypeNameBase}[]");
        _insert = $"INSERT INTO {db.Table<TRow>()} AS t ({string.Join(", ", properties.Select(Column))}) SELECT * FROM unnest({string.Join(", ", arrays)})";

        var key = entity.FindPrimaryKey()!.Properties;
        var content = properties.Except(key).Select(Column).ToList();
        _upsert = $"""
            {_insert}
            ON CONFLICT ({string.Join(", ", key.Select(Column))}) DO UPDATE SET {string.Join(", ", content.Select(c => $"{c} = excluded.{c}"))}
            WHERE ({string.Join(", ", content.Select(c => "t." + c))}) IS DISTINCT FROM ({string.Join(", ", content.Select(c => "excluded." + c))})
            """;
    }

    /// <summary>Inserts the rows.</summary>
    public Task InsertAsync(IReadOnlyList<TRow> rows, CancellationToken ct) => WriteAsync(_insert, rows, ct);

    /// <summary>Inserts the rows, or updates those whose key exists and whose content differs.</summary>
    public Task UpsertAsync(IReadOnlyList<TRow> rows, CancellationToken ct) => WriteAsync(_upsert, rows, ct);

    private async Task WriteAsync(string statement, IReadOnlyList<TRow> rows, CancellationToken ct)
    {
        for (var start = 0; start < rows.Count; start += RowsPerStatement)
        {
            var count = Math.Min(RowsPerStatement, rows.Count - start);
            var arrays = new object[_columns.Count];
            for (var c = 0; c < _columns.Count; c++)
            {
                var (getter, type) = _columns[c];
                var array = Array.CreateInstance(type, count);
                for (var r = 0; r < count; r++)
                    array.SetValue(getter.GetClrValueUsingContainingEntity(rows[start + r]), r);
                arrays[c] = array;
            }
            await _db.Database.ExecuteSqlRawAsync(statement, arrays, ct);
        }
    }
}
