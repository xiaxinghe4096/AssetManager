using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AssetManager.Core;

/// <summary>
/// SQLite 索引：assets 表记录目录快照，metadata 表记录标签/备注/评分。
/// 数据库只是文件夹的缓存与补充，可随时重建。
/// </summary>
public sealed class IndexStore
{
    private readonly LibraryPaths _paths;
    private readonly string _connectionString;

    public IndexStore(LibraryPaths paths)
    {
        _paths = paths;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(_paths.MetaDir);
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 8000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(_paths.MetaDir);
        Directory.CreateDirectory(_paths.ThumbsDir);

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;

            CREATE TABLE IF NOT EXISTS assets (
                relative_path TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                extension TEXT NOT NULL DEFAULT '',
                is_directory INTEGER NOT NULL DEFAULT 0,
                size INTEGER NOT NULL DEFAULT 0,
                modified_utc TEXT NOT NULL,
                created_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_assets_name ON assets(name COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS idx_assets_extension ON assets(extension);

            CREATE TABLE IF NOT EXISTS metadata (
                relative_path TEXT PRIMARY KEY COLLATE NOCASE,
                tags TEXT NOT NULL DEFAULT '[]',
                note TEXT NOT NULL DEFAULT '',
                rating INTEGER NOT NULL DEFAULT 0,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS audit_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_utc TEXT NOT NULL,
                actor TEXT NOT NULL,
                action TEXT NOT NULL,
                relative_path TEXT,
                detail TEXT
            );

            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS file_links (
                relative_path TEXT PRIMARY KEY COLLATE NOCASE,
                file_identity TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_file_links_identity ON file_links(file_identity);

            CREATE TABLE IF NOT EXISTS asset_hashes (
                relative_path TEXT PRIMARY KEY COLLATE NOCASE,
                size INTEGER NOT NULL DEFAULT 0,
                modified_ticks INTEGER NOT NULL DEFAULT 0,
                sha256 TEXT,
                dhash TEXT,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS trash (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                original_relative_path TEXT NOT NULL,
                trash_relative_path TEXT NOT NULL,
                name TEXT NOT NULL,
                is_directory INTEGER NOT NULL DEFAULT 0,
                size INTEGER NOT NULL DEFAULT 0,
                deleted_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS asset_media (
                relative_path TEXT PRIMARY KEY COLLATE NOCASE,
                size INTEGER NOT NULL DEFAULT 0,
                modified_utc TEXT NOT NULL DEFAULT '',
                width INTEGER NOT NULL DEFAULT 0,
                height INTEGER NOT NULL DEFAULT 0,
                aspect REAL NOT NULL DEFAULT 0,
                duration REAL NOT NULL DEFAULT 0,
                is_ai INTEGER NOT NULL DEFAULT 0,
                ai_provider TEXT NOT NULL DEFAULT '',
                ai_model TEXT NOT NULL DEFAULT '',
                ai_prompt TEXT NOT NULL DEFAULT '',
                ai_negative TEXT NOT NULL DEFAULT '',
                ai_sampler TEXT NOT NULL DEFAULT '',
                ai_scheduler TEXT NOT NULL DEFAULT '',
                ai_seed TEXT NOT NULL DEFAULT '',
                dominant_color TEXT NOT NULL DEFAULT '',
                color_bucket TEXT NOT NULL DEFAULT '',
                brightness REAL NOT NULL DEFAULT 0,
                updated_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_media_ai ON asset_media(is_ai);
            CREATE INDEX IF NOT EXISTS idx_media_model ON asset_media(ai_model COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS idx_media_color ON asset_media(color_bucket);
            CREATE INDEX IF NOT EXISTS idx_media_size ON asset_media(width, height);
            """;
        cmd.ExecuteNonQuery();

        EnsureColumn(conn, "metadata", "ai_processed_utc", "TEXT");
        EnsureColumn(conn, "metadata", "reverse_prompt", "TEXT");
    }

    private static void EnsureColumn(SqliteConnection conn, string table, string column, string definition)
    {
        var exists = false;
        using (var check = conn.CreateCommand())
        {
            check.CommandText = $"PRAGMA table_info({table});";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }
        if (exists) return;
        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    // ---------- 索引维护 ----------

    private static string FormatDate(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static DateTime? ParseOptionalDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try { return ParseDate(s); }
        catch { return null; }
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string PrefixPattern(string rel) => EscapeLike(rel) + "/%";

    public IndexReplaceResult ReplaceAll(IReadOnlyDictionary<string, AssetRecord> snapshot)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        // 读取现有快照，全量扫描时只更新有变化的记录，避免大库每次重扫都写全部行
        var existing = new Dictionary<string, (string Name, string Extension, bool IsDir, long Size, string Modified, string Created)>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT relative_path, name, extension, is_directory, size, modified_utc, created_utc FROM assets";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                existing[reader.GetString(0)] = (
                    reader.GetString(1), reader.GetString(2), reader.GetInt64(3) != 0,
                    reader.GetInt64(4), reader.GetString(5), reader.GetString(6));
            }
        }

        var upserted = 0;
        using (var upsert = conn.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO assets(relative_path, name, extension, is_directory, size, modified_utc, created_utc)
                VALUES($p, $n, $e, $d, $s, $m, $c)
                ON CONFLICT(relative_path) DO UPDATE SET
                    name = excluded.name,
                    extension = excluded.extension,
                    is_directory = excluded.is_directory,
                    size = excluded.size,
                    modified_utc = excluded.modified_utc,
                    created_utc = excluded.created_utc;
                """;
            var pP = upsert.Parameters.Add("$p", SqliteType.Text);
            var pN = upsert.Parameters.Add("$n", SqliteType.Text);
            var pE = upsert.Parameters.Add("$e", SqliteType.Text);
            var pD = upsert.Parameters.Add("$d", SqliteType.Integer);
            var pS = upsert.Parameters.Add("$s", SqliteType.Integer);
            var pM = upsert.Parameters.Add("$m", SqliteType.Text);
            var pC = upsert.Parameters.Add("$c", SqliteType.Text);

            foreach (var record in snapshot.Values)
            {
                var name = record.Name;
                var ext = record.Extension;
                var isDir = record.IsDirectory;
                var modified = FormatDate(record.ModifiedUtc);
                var created = FormatDate(record.CreatedUtc);

                if (existing.TryGetValue(record.RelativePath, out var old)
                    && old.Name == name && old.Extension == ext && old.IsDir == isDir
                    && old.Size == record.Size && old.Modified == modified && old.Created == created)
                {
                    continue;
                }

                pP.Value = record.RelativePath;
                pN.Value = name;
                pE.Value = ext;
                pD.Value = isDir ? 1 : 0;
                pS.Value = record.Size;
                pM.Value = modified;
                pC.Value = created;
                upsert.ExecuteNonQuery();
                upserted++;
            }
        }

        var removed = 0;
        var missing = existing.Keys.Where(p => !snapshot.ContainsKey(p)).ToList();
        if (missing.Count > 0)
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM assets WHERE relative_path = @p";
            var pDel = del.Parameters.Add("@p", SqliteType.Text);
            foreach (var path in missing)
            {
                pDel.Value = path;
                removed += del.ExecuteNonQuery();
            }

            using var delMedia = conn.CreateCommand();
            delMedia.Transaction = tx;
            delMedia.CommandText = "DELETE FROM asset_media WHERE relative_path = @p COLLATE NOCASE";
            var pMedia = delMedia.Parameters.Add("@p", SqliteType.Text);
            foreach (var path in missing)
            {
                pMedia.Value = path;
                delMedia.ExecuteNonQuery();
            }
        }

        var addedPaths = snapshot.Keys.Where(p => !existing.ContainsKey(p)).ToList();
        tx.Commit();
        return new IndexReplaceResult
        {
            Upserted = upserted,
            Removed = removed,
            AddedPaths = addedPaths,
            RemovedPaths = missing
        };
    }

    public void Upsert(AssetRecord record)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO assets(relative_path, name, extension, is_directory, size, modified_utc, created_utc)
            VALUES($p, $n, $e, $d, $s, $m, $c)
            ON CONFLICT(relative_path) DO UPDATE SET
                name = excluded.name,
                extension = excluded.extension,
                is_directory = excluded.is_directory,
                size = excluded.size,
                modified_utc = excluded.modified_utc,
                created_utc = excluded.created_utc;
            """;
        cmd.Parameters.AddWithValue("$p", record.RelativePath);
        cmd.Parameters.AddWithValue("$n", record.Name);
        cmd.Parameters.AddWithValue("$e", record.Extension);
        cmd.Parameters.AddWithValue("$d", record.IsDirectory ? 1 : 0);
        cmd.Parameters.AddWithValue("$s", record.Size);
        cmd.Parameters.AddWithValue("$m", FormatDate(record.ModifiedUtc));
        cmd.Parameters.AddWithValue("$c", FormatDate(record.CreatedUtc));
        cmd.ExecuteNonQuery();
    }

    public void UpsertMany(IEnumerable<AssetRecord> records)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO assets(relative_path, name, extension, is_directory, size, modified_utc, created_utc)
            VALUES($p, $n, $e, $d, $s, $m, $c)
            ON CONFLICT(relative_path) DO UPDATE SET
                name = excluded.name,
                extension = excluded.extension,
                is_directory = excluded.is_directory,
                size = excluded.size,
                modified_utc = excluded.modified_utc,
                created_utc = excluded.created_utc;
            """;
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        var pN = cmd.Parameters.Add("$n", SqliteType.Text);
        var pE = cmd.Parameters.Add("$e", SqliteType.Text);
        var pD = cmd.Parameters.Add("$d", SqliteType.Integer);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pM = cmd.Parameters.Add("$m", SqliteType.Text);
        var pC = cmd.Parameters.Add("$c", SqliteType.Text);
        foreach (var record in records)
        {
            pP.Value = record.RelativePath;
            pN.Value = record.Name;
            pE.Value = record.Extension;
            pD.Value = record.IsDirectory ? 1 : 0;
            pS.Value = record.Size;
            pM.Value = FormatDate(record.ModifiedUtc);
            pC.Value = FormatDate(record.CreatedUtc);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>移除某个路径（及其子路径）的索引与元数据，用于外部删除 / 回收站删除。</summary>
    public void RemovePath(string relativePath)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        foreach (var table in new[] { "assets", "metadata", "file_links", "asset_hashes", "asset_media" })
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                DELETE FROM {table}
                WHERE relative_path = @rel COLLATE NOCASE
                   OR relative_path LIKE @prefix ESCAPE '\';
                """;
            cmd.Parameters.AddWithValue("@rel", rel);
            cmd.Parameters.AddWithValue("@prefix", PrefixPattern(rel));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>批量移除多个路径（及其子路径）的索引与元数据，共用一次事务以加快大批量删除。</summary>
    public void RemovePaths(IEnumerable<string> relativePaths)
    {
        var rels = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in relativePaths)
        {
            string rel;
            try { rel = LibraryPaths.NormalizeRelative(raw); }
            catch { continue; }
            if (rel.Length == 0 || !seen.Add(rel)) continue;
            rels.Add(rel);
        }
        if (rels.Count == 0) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var tables = new[] { "assets", "metadata", "file_links", "asset_hashes", "asset_media" };
        foreach (var rel in rels)
        {
            var prefix = PrefixPattern(rel);
            foreach (var table in tables)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    DELETE FROM {table}
                    WHERE relative_path = @rel COLLATE NOCASE
                       OR relative_path LIKE @prefix ESCAPE '\';
                    """;
                cmd.Parameters.AddWithValue("@rel", rel);
                cmd.Parameters.AddWithValue("@prefix", prefix);
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    /// <summary>文件或目录改名 / 移动后，把索引与元数据中的路径前缀一并迁移。</summary>
    public void MovePaths(string oldRelative, string newRelative)
    {
        var oldRel = LibraryPaths.NormalizeRelative(oldRelative);
        var newRel = LibraryPaths.NormalizeRelative(newRelative);
        if (oldRel.Length == 0 || string.Equals(oldRel, newRel, StringComparison.OrdinalIgnoreCase)) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        // assets
        var assetRows = new List<AssetRecord>();
        using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT relative_path, name, extension, is_directory, size, modified_utc, created_utc
                FROM assets
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            select.Parameters.AddWithValue("@old", oldRel);
            select.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var suffix = path.Length > oldRel.Length ? path[oldRel.Length..] : "";
                assetRows.Add(new AssetRecord
                {
                    RelativePath = newRel + suffix,
                    Name = LibraryPaths.GetName(newRel + suffix),
                    Extension = reader.GetString(2),
                    IsDirectory = reader.GetInt64(3) != 0,
                    Size = reader.GetInt64(4),
                    ModifiedUtc = ParseDate(reader.GetString(5)),
                    CreatedUtc = ParseDate(reader.GetString(6))
                });
            }
        }

        // metadata
        var metaRows = new List<(string Path, string Tags, string Note, int Rating, string Updated, string? AiProcessed, string ReversePrompt)>();
        using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT relative_path, tags, note, rating, updated_utc, COALESCE(ai_processed_utc, ''), COALESCE(reverse_prompt, '')
                FROM metadata
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            select.Parameters.AddWithValue("@old", oldRel);
            select.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var suffix = path.Length > oldRel.Length ? path[oldRel.Length..] : "";
                metaRows.Add((newRel + suffix, reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6)));
            }
        }

        // file_links
        var linkRows = new List<(string Path, string Identity)>();
        using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT relative_path, file_identity FROM file_links
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            select.Parameters.AddWithValue("@old", oldRel);
            select.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var suffix = path.Length > oldRel.Length ? path[oldRel.Length..] : "";
                linkRows.Add((newRel + suffix, reader.GetString(1)));
            }
        }

        // asset_hashes
        var hashRows = new List<FileHashRecord>();
        using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT relative_path, size, modified_ticks, sha256, dhash, updated_utc FROM asset_hashes
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            select.Parameters.AddWithValue("@old", oldRel);
            select.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var suffix = path.Length > oldRel.Length ? path[oldRel.Length..] : "";
                hashRows.Add(new FileHashRecord
                {
                    RelativePath = newRel + suffix,
                    Size = reader.GetInt64(1),
                    ModifiedTicks = reader.GetInt64(2),
                    Sha256 = reader.IsDBNull(3) ? null : reader.GetString(3),
                    DHash = reader.IsDBNull(4) ? null : reader.GetString(4),
                    UpdatedUtc = ParseDate(reader.GetString(5))
                });
            }
        }

        // asset_media
        var mediaRows = new List<AssetMediaRecord>();
        using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT relative_path, size, modified_utc, width, height, aspect, duration, is_ai,
                       ai_provider, ai_model, ai_prompt, ai_negative, ai_sampler, ai_scheduler, ai_seed,
                       dominant_color, color_bucket, brightness, updated_utc
                FROM asset_media
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            select.Parameters.AddWithValue("@old", oldRel);
            select.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var suffix = path.Length > oldRel.Length ? path[oldRel.Length..] : "";
                mediaRows.Add(new AssetMediaRecord
                {
                    RelativePath = newRel + suffix,
                    Size = reader.GetInt64(1),
                    ModifiedUtc = ParseDate(reader.GetString(2)),
                    Width = reader.GetInt32(3),
                    Height = reader.GetInt32(4),
                    Aspect = reader.GetDouble(5),
                    DurationSeconds = reader.GetDouble(6),
                    IsAi = reader.GetInt64(7) != 0,
                    AiProvider = reader.GetString(8),
                    AiModel = reader.GetString(9),
                    AiPositivePrompt = reader.GetString(10),
                    AiNegativePrompt = reader.GetString(11),
                    AiSampler = reader.GetString(12),
                    AiScheduler = reader.GetString(13),
                    AiSeed = reader.GetString(14),
                    DominantColor = reader.GetString(15),
                    ColorBucket = reader.GetString(16),
                    Brightness = reader.GetDouble(17),
                    UpdatedUtc = ParseDate(reader.GetString(18))
                });
            }
        }

        using (var delAssets = conn.CreateCommand())
        {
            delAssets.Transaction = tx;
            delAssets.CommandText = """
                DELETE FROM assets
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            delAssets.Parameters.AddWithValue("@old", oldRel);
            delAssets.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            delAssets.ExecuteNonQuery();
        }

        using (var delMeta = conn.CreateCommand())
        {
            delMeta.Transaction = tx;
            delMeta.CommandText = """
                DELETE FROM metadata
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            delMeta.Parameters.AddWithValue("@old", oldRel);
            delMeta.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            delMeta.ExecuteNonQuery();
        }

        foreach (var table in new[] { "file_links", "asset_hashes", "asset_media" })
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"""
                DELETE FROM {table}
                WHERE relative_path = @old COLLATE NOCASE OR relative_path LIKE @prefix ESCAPE '\';
                """;
            del.Parameters.AddWithValue("@old", oldRel);
            del.Parameters.AddWithValue("@prefix", PrefixPattern(oldRel));
            del.ExecuteNonQuery();
        }

        using (var insAsset = conn.CreateCommand())
        {
            insAsset.Transaction = tx;
            insAsset.CommandText = """
                INSERT OR REPLACE INTO assets(relative_path, name, extension, is_directory, size, modified_utc, created_utc)
                VALUES($p, $n, $e, $d, $s, $m, $c);
                """;
            var pP = insAsset.Parameters.Add("$p", SqliteType.Text);
            var pN = insAsset.Parameters.Add("$n", SqliteType.Text);
            var pE = insAsset.Parameters.Add("$e", SqliteType.Text);
            var pD = insAsset.Parameters.Add("$d", SqliteType.Integer);
            var pS = insAsset.Parameters.Add("$s", SqliteType.Integer);
            var pM = insAsset.Parameters.Add("$m", SqliteType.Text);
            var pC = insAsset.Parameters.Add("$c", SqliteType.Text);
            foreach (var r in assetRows)
            {
                pP.Value = r.RelativePath;
                pN.Value = r.Name;
                pE.Value = r.Extension;
                pD.Value = r.IsDirectory ? 1 : 0;
                pS.Value = r.Size;
                pM.Value = FormatDate(r.ModifiedUtc);
                pC.Value = FormatDate(r.CreatedUtc);
                insAsset.ExecuteNonQuery();
            }
        }

        using (var insMeta = conn.CreateCommand())
        {
            insMeta.Transaction = tx;
            insMeta.CommandText = """
                INSERT OR REPLACE INTO metadata(relative_path, tags, note, rating, updated_utc, ai_processed_utc, reverse_prompt)
                VALUES($p, $t, $n, $r, $u, $a, $rp);
                """;
            insMeta.Parameters.Add("$p", SqliteType.Text);
            insMeta.Parameters.Add("$t", SqliteType.Text);
            insMeta.Parameters.Add("$n", SqliteType.Text);
            insMeta.Parameters.Add("$r", SqliteType.Integer);
            insMeta.Parameters.Add("$u", SqliteType.Text);
            insMeta.Parameters.Add("$a", SqliteType.Text);
            insMeta.Parameters.Add("$rp", SqliteType.Text);
            foreach (var m in metaRows)
            {
                insMeta.Parameters["$p"].Value = m.Path;
                insMeta.Parameters["$t"].Value = m.Tags;
                insMeta.Parameters["$n"].Value = m.Note;
                insMeta.Parameters["$r"].Value = m.Rating;
                insMeta.Parameters["$u"].Value = m.Updated;
                insMeta.Parameters["$a"].Value = string.IsNullOrWhiteSpace(m.AiProcessed) ? DBNull.Value : m.AiProcessed;
                insMeta.Parameters["$rp"].Value = m.ReversePrompt ?? "";
                insMeta.ExecuteNonQuery();
            }
        }

        using (var insLink = conn.CreateCommand())
        {
            insLink.Transaction = tx;
            insLink.CommandText = "INSERT OR REPLACE INTO file_links(relative_path, file_identity) VALUES($p, $i);";
            insLink.Parameters.Add("$p", SqliteType.Text);
            insLink.Parameters.Add("$i", SqliteType.Text);
            foreach (var l in linkRows)
            {
                insLink.Parameters["$p"].Value = l.Path;
                insLink.Parameters["$i"].Value = l.Identity;
                insLink.ExecuteNonQuery();
            }
        }

        using (var insHash = conn.CreateCommand())
        {
            insHash.Transaction = tx;
            insHash.CommandText = """
                INSERT OR REPLACE INTO asset_hashes(relative_path, size, modified_ticks, sha256, dhash, updated_utc)
                VALUES($p, $s, $m, $sha, $dh, $u);
                """;
            insHash.Parameters.Add("$p", SqliteType.Text);
            insHash.Parameters.Add("$s", SqliteType.Integer);
            insHash.Parameters.Add("$m", SqliteType.Integer);
            insHash.Parameters.Add("$sha", SqliteType.Text);
            insHash.Parameters.Add("$dh", SqliteType.Text);
            insHash.Parameters.Add("$u", SqliteType.Text);
            foreach (var h in hashRows)
            {
                insHash.Parameters["$p"].Value = h.RelativePath;
                insHash.Parameters["$s"].Value = h.Size;
                insHash.Parameters["$m"].Value = h.ModifiedTicks;
                insHash.Parameters["$sha"].Value = (object?)h.Sha256 ?? DBNull.Value;
                insHash.Parameters["$dh"].Value = (object?)h.DHash ?? DBNull.Value;
                insHash.Parameters["$u"].Value = FormatDate(h.UpdatedUtc);
                insHash.ExecuteNonQuery();
            }
        }

        using (var insMedia = conn.CreateCommand())
        {
            insMedia.Transaction = tx;
            insMedia.CommandText = """
                INSERT OR REPLACE INTO asset_media(
                    relative_path, size, modified_utc, width, height, aspect, duration, is_ai,
                    ai_provider, ai_model, ai_prompt, ai_negative, ai_sampler, ai_scheduler, ai_seed,
                    dominant_color, color_bucket, brightness, updated_utc)
                VALUES($p, $s, $mu, $w, $h, $a, $dur, $ai,
                       $prov, $model, $prompt, $neg, $sampler, $scheduler, $seed,
                       $color, $bucket, $bright, $u);
                """;
            insMedia.Parameters.Add("$p", SqliteType.Text);
            insMedia.Parameters.Add("$s", SqliteType.Integer);
            insMedia.Parameters.Add("$mu", SqliteType.Text);
            insMedia.Parameters.Add("$w", SqliteType.Integer);
            insMedia.Parameters.Add("$h", SqliteType.Integer);
            insMedia.Parameters.Add("$a", SqliteType.Real);
            insMedia.Parameters.Add("$dur", SqliteType.Real);
            insMedia.Parameters.Add("$ai", SqliteType.Integer);
            insMedia.Parameters.Add("$prov", SqliteType.Text);
            insMedia.Parameters.Add("$model", SqliteType.Text);
            insMedia.Parameters.Add("$prompt", SqliteType.Text);
            insMedia.Parameters.Add("$neg", SqliteType.Text);
            insMedia.Parameters.Add("$sampler", SqliteType.Text);
            insMedia.Parameters.Add("$scheduler", SqliteType.Text);
            insMedia.Parameters.Add("$seed", SqliteType.Text);
            insMedia.Parameters.Add("$color", SqliteType.Text);
            insMedia.Parameters.Add("$bucket", SqliteType.Text);
            insMedia.Parameters.Add("$bright", SqliteType.Real);
            insMedia.Parameters.Add("$u", SqliteType.Text);
            foreach (var r in mediaRows)
            {
                insMedia.Parameters["$p"].Value = r.RelativePath;
                insMedia.Parameters["$s"].Value = r.Size;
                insMedia.Parameters["$mu"].Value = FormatDate(r.ModifiedUtc);
                insMedia.Parameters["$w"].Value = r.Width;
                insMedia.Parameters["$h"].Value = r.Height;
                insMedia.Parameters["$a"].Value = r.Aspect;
                insMedia.Parameters["$dur"].Value = r.DurationSeconds;
                insMedia.Parameters["$ai"].Value = r.IsAi ? 1 : 0;
                insMedia.Parameters["$prov"].Value = r.AiProvider;
                insMedia.Parameters["$model"].Value = r.AiModel;
                insMedia.Parameters["$prompt"].Value = r.AiPositivePrompt;
                insMedia.Parameters["$neg"].Value = r.AiNegativePrompt;
                insMedia.Parameters["$sampler"].Value = r.AiSampler;
                insMedia.Parameters["$scheduler"].Value = r.AiScheduler;
                insMedia.Parameters["$seed"].Value = r.AiSeed;
                insMedia.Parameters["$color"].Value = r.DominantColor;
                insMedia.Parameters["$bucket"].Value = r.ColorBucket;
                insMedia.Parameters["$bright"].Value = r.Brightness;
                insMedia.Parameters["$u"].Value = FormatDate(r.UpdatedUtc);
                insMedia.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    // ---------- 查询 ----------

    private static AssetRecord ReadAsset(SqliteDataReader reader) => new()
    {
        RelativePath = reader.GetString(0),
        Name = reader.GetString(1),
        Extension = reader.GetString(2),
        IsDirectory = reader.GetInt64(3) != 0,
        Size = reader.GetInt64(4),
        ModifiedUtc = ParseDate(reader.GetString(5)),
        CreatedUtc = ParseDate(reader.GetString(6))
    };

    public AssetRecord? GetAsset(string relativePath)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT relative_path, name, extension, is_directory, size, modified_utc, created_utc
            FROM assets WHERE relative_path = @rel COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("@rel", rel);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadAsset(reader) : null;
    }

    private static IReadOnlyList<string> ParseTags(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            var tags = JsonSerializer.Deserialize<List<string>>(json);
            return tags is null ? Array.Empty<string>() : tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public AssetMetadata GetMetadata(string relativePath)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT relative_path, tags, note, rating, updated_utc, COALESCE(ai_processed_utc, ''), COALESCE(reverse_prompt, '')
            FROM metadata WHERE relative_path = @rel COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("@rel", rel);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return new AssetMetadata { RelativePath = rel };

        return new AssetMetadata
        {
            RelativePath = reader.GetString(0),
            Tags = ParseTags(reader.GetString(1)),
            Note = reader.GetString(2),
            Rating = reader.GetInt32(3),
            UpdatedUtc = ParseDate(reader.GetString(4)),
            AiProcessedUtc = ParseOptionalDate(reader.IsDBNull(5) ? null : reader.GetString(5)),
            ReversePrompt = reader.GetString(6)
        };
    }

    public Dictionary<string, AssetMetadata> GetAllMetadata()
    {
        var result = new Dictionary<string, AssetMetadata>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT relative_path, tags, note, rating, updated_utc, COALESCE(ai_processed_utc, ''), COALESCE(reverse_prompt, '') FROM metadata;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var meta = new AssetMetadata
            {
                RelativePath = reader.GetString(0),
                Tags = ParseTags(reader.GetString(1)),
                Note = reader.GetString(2),
                Rating = reader.GetInt32(3),
                UpdatedUtc = ParseDate(reader.GetString(4)),
                AiProcessedUtc = ParseOptionalDate(reader.IsDBNull(5) ? null : reader.GetString(5)),
                ReversePrompt = reader.GetString(6)
            };
            result[meta.RelativePath] = meta;
        }
        return result;
    }

    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags is null) return Array.Empty<string>();
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var tag = raw.Trim();
            if (tag.Length > 64) tag = tag[..64];
            if (seen.Add(tag)) result.Add(tag);
        }
        return result;
    }

    public AssetMetadata SetMetadata(string relativePath, IEnumerable<string>? tags, string? note, int rating,
        string? reversePrompt = null)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) throw new InvalidOperationException("不能给库根目录设置元数据");

        var normalizedTags = NormalizeTags(tags);
        var normalizedNote = note ?? "";
        var normalizedRating = Math.Clamp(rating, 0, 5);
        var now = DateTime.UtcNow;

        using var conn = Open();
        string existingPrompt = "";
        if (reversePrompt is null)
        {
            using var readPrompt = conn.CreateCommand();
            readPrompt.CommandText = "SELECT COALESCE(reverse_prompt, '') FROM metadata WHERE relative_path = @p COLLATE NOCASE;";
            readPrompt.Parameters.AddWithValue("@p", rel);
            existingPrompt = Convert.ToString(readPrompt.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
        }
        var normalizedPrompt = reversePrompt is null ? existingPrompt : reversePrompt.Trim();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO metadata(relative_path, tags, note, rating, updated_utc, reverse_prompt)
            VALUES($p, $t, $n, $r, $u, $rp)
            ON CONFLICT(relative_path) DO UPDATE SET
                tags = excluded.tags,
                note = excluded.note,
                rating = excluded.rating,
                updated_utc = excluded.updated_utc,
                reverse_prompt = excluded.reverse_prompt;
            """;
        cmd.Parameters.AddWithValue("$p", rel);
        cmd.Parameters.AddWithValue("$t", JsonSerializer.Serialize(normalizedTags, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        cmd.Parameters.AddWithValue("$n", normalizedNote);
        cmd.Parameters.AddWithValue("$r", normalizedRating);
        cmd.Parameters.AddWithValue("$u", FormatDate(now));
        cmd.Parameters.AddWithValue("$rp", normalizedPrompt);
        cmd.ExecuteNonQuery();

        string? aiProcessed = null;
        using (var select = conn.CreateCommand())
        {
            select.CommandText = "SELECT COALESCE(ai_processed_utc, '') FROM metadata WHERE relative_path = @p COLLATE NOCASE;";
            select.Parameters.AddWithValue("@p", rel);
            var value = select.ExecuteScalar();
            aiProcessed = value is null || value is DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        return new AssetMetadata
        {
            RelativePath = rel,
            Tags = normalizedTags,
            Note = normalizedNote,
            Rating = normalizedRating,
            UpdatedUtc = now,
            AiProcessedUtc = ParseOptionalDate(aiProcessed),
            ReversePrompt = normalizedPrompt
        };
    }

    /// <summary>单独保存 / 清除素材的中文提示词，保留标签、备注、评分与 AI 处理标记。</summary>
    public AssetMetadata SetReversePrompt(string relativePath, string? prompt)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) throw new InvalidOperationException("不能给库根目录设置元数据");
        var normalized = (prompt ?? "").Trim();
        var now = DateTime.UtcNow;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO metadata(relative_path, tags, note, rating, updated_utc, reverse_prompt)
            VALUES($p, '[]', '', 0, $u, $rp)
            ON CONFLICT(relative_path) DO UPDATE SET
                reverse_prompt = excluded.reverse_prompt,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$p", rel);
        cmd.Parameters.AddWithValue("$u", FormatDate(now));
        cmd.Parameters.AddWithValue("$rp", normalized);
        cmd.ExecuteNonQuery();
        return GetMetadata(rel);
    }

    /// <summary>标记素材已被 AI 智能处理（命名 / 描述 / 标签 / 分类），保留已有标签、备注与评分。</summary>
    public AssetMetadata MarkAiProcessed(string relativePath, DateTime? timestamp = null)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) throw new InvalidOperationException("不能给库根目录设置元数据");
        var now = (timestamp ?? DateTime.UtcNow).ToUniversalTime();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO metadata(relative_path, tags, note, rating, updated_utc, ai_processed_utc)
            VALUES($p, '[]', '', 0, $u, $a)
            ON CONFLICT(relative_path) DO UPDATE SET
                ai_processed_utc = excluded.ai_processed_utc,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$p", rel);
        cmd.Parameters.AddWithValue("$u", FormatDate(now));
        cmd.Parameters.AddWithValue("$a", FormatDate(now));
        cmd.ExecuteNonQuery();
        return GetMetadata(rel);
    }

    public IReadOnlyList<AssetItem> Search(SearchQuery query)
    {
        var sql = new StringBuilder("""
            SELECT a.relative_path, a.name, a.extension, a.is_directory, a.size, a.modified_utc, a.created_utc,
                   COALESCE(m.tags, '[]'), COALESCE(m.note, ''), COALESCE(m.rating, 0),
                   COALESCE(md.width, 0), COALESCE(md.height, 0), COALESCE(md.aspect, 0),
                   COALESCE(md.color_bucket, ''), COALESCE(md.dominant_color, ''),
                   COALESCE(md.is_ai, 0), COALESCE(md.ai_model, ''), COALESCE(m.ai_processed_utc, ''),
                   COALESCE(m.reverse_prompt, '')
            FROM assets a
            LEFT JOIN metadata m ON m.relative_path = a.relative_path
            LEFT JOIN asset_media md ON md.relative_path = a.relative_path
            WHERE 1 = 1
            """);

        var parameters = new List<(string Name, object Value)>();

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            sql.Append(@" AND (a.name LIKE @text ESCAPE '\' OR a.relative_path LIKE @text ESCAPE '\' OR m.note LIKE @text ESCAPE '\'
                OR COALESCE(m.tags, '') LIKE @text ESCAPE '\'
                OR COALESCE(md.ai_prompt, '') LIKE @text ESCAPE '\'
                OR COALESCE(md.ai_negative, '') LIKE @text ESCAPE '\'
                OR COALESCE(md.ai_model, '') LIKE @text ESCAPE '\'
                OR COALESCE(md.ai_provider, '') LIKE @text ESCAPE '\')");
            parameters.Add(("@text", "%" + EscapeLike(query.Text.Trim()) + "%"));
        }

        if (query.DirectoriesOnly is bool dirsOnly)
        {
            sql.Append(" AND a.is_directory = @isDir");
            parameters.Add(("@isDir", dirsOnly ? 1 : 0));
        }

        var extensions = query.Extensions?
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().TrimStart('.').ToLowerInvariant())
            .Distinct()
            .ToList();
        if (extensions is { Count: > 0 })
        {
            var names = new List<string>();
            for (var i = 0; i < extensions.Count; i++)
            {
                var name = "@ext" + i;
                names.Add(name);
                parameters.Add((name, extensions[i]));
            }
            sql.Append($" AND a.extension IN ({string.Join(", ", names)})");
        }

        if (query.MinSize is long minSize)
        {
            sql.Append(" AND a.is_directory = 0 AND a.size >= @minSize");
            parameters.Add(("@minSize", minSize));
        }

        if (query.MaxSize is long maxSize)
        {
            sql.Append(" AND a.is_directory = 0 AND a.size <= @maxSize");
            parameters.Add(("@maxSize", maxSize));
        }

        if (query.ModifiedAfterUtc is DateTime after)
        {
            sql.Append(" AND a.modified_utc >= @after");
            parameters.Add(("@after", FormatDate(after)));
        }

        if (query.ModifiedBeforeUtc is DateTime before)
        {
            sql.Append(" AND a.modified_utc <= @before");
            parameters.Add(("@before", FormatDate(before)));
        }

        if (query.CreatedAfterUtc is DateTime createdAfter)
        {
            sql.Append(" AND a.created_utc >= @createdAfter");
            parameters.Add(("@createdAfter", FormatDate(createdAfter)));
        }

        if (query.UnannotatedOnly)
        {
            sql.Append(" AND a.is_directory = 0 AND (m.relative_path IS NULL OR (m.tags = '[]' AND COALESCE(m.rating, 0) = 0 AND TRIM(COALESCE(m.note, '')) = ''))");
        }

        if (query.MinRating is int minRating)
        {
            sql.Append(" AND COALESCE(m.rating, 0) >= @minRating");
            parameters.Add(("@minRating", minRating));
        }

        // ---------- AI 元数据 / 媒体属性筛选 ----------
        if (query.AiOnly is bool aiOnly)
        {
            sql.Append(aiOnly ? " AND COALESCE(md.is_ai, 0) = 1" : " AND COALESCE(md.is_ai, 0) = 0");
        }

        if (!string.IsNullOrWhiteSpace(query.AiModel))
        {
            sql.Append(@" AND COALESCE(md.ai_model, '') LIKE @aiModel ESCAPE '\'");
            parameters.Add(("@aiModel", "%" + EscapeLike(query.AiModel.Trim()) + "%"));
        }

        if (!string.IsNullOrWhiteSpace(query.AiProvider))
        {
            sql.Append(@" AND COALESCE(md.ai_provider, '') LIKE @aiProvider ESCAPE '\'");
            parameters.Add(("@aiProvider", "%" + EscapeLike(query.AiProvider.Trim()) + "%"));
        }

        if (!string.IsNullOrWhiteSpace(query.PromptText))
        {
            sql.Append(@" AND (COALESCE(md.ai_prompt, '') LIKE @prompt ESCAPE '\' OR COALESCE(md.ai_negative, '') LIKE @prompt ESCAPE '\')");
            parameters.Add(("@prompt", "%" + EscapeLike(query.PromptText.Trim()) + "%"));
        }

        if (query.MinWidth is int minWidth)
        {
            sql.Append(" AND COALESCE(md.width, 0) > 0 AND md.width >= @minWidth");
            parameters.Add(("@minWidth", minWidth));
        }

        if (query.MaxWidth is int maxWidth)
        {
            sql.Append(" AND COALESCE(md.width, 0) > 0 AND md.width <= @maxWidth");
            parameters.Add(("@maxWidth", maxWidth));
        }

        if (query.MinHeight is int minHeight)
        {
            sql.Append(" AND COALESCE(md.height, 0) > 0 AND md.height >= @minHeight");
            parameters.Add(("@minHeight", minHeight));
        }

        if (query.MaxHeight is int maxHeight)
        {
            sql.Append(" AND COALESCE(md.height, 0) > 0 AND md.height <= @maxHeight");
            parameters.Add(("@maxHeight", maxHeight));
        }

        if (!string.IsNullOrWhiteSpace(query.Orientation))
        {
            switch (query.Orientation.Trim().ToLowerInvariant())
            {
                case "landscape":
                case "horizontal":
                    sql.Append(" AND COALESCE(md.width, 0) > 0 AND md.width > md.height * 1.05");
                    break;
                case "portrait":
                case "vertical":
                    sql.Append(" AND COALESCE(md.height, 0) > 0 AND md.height > md.width * 1.05");
                    break;
                case "square":
                    sql.Append(" AND COALESCE(md.width, 0) > 0 AND ABS(md.width - md.height) <= MAX(md.width, md.height) * 0.05");
                    break;
            }
        }

        if (query.MinDuration is double minDuration)
        {
            sql.Append(" AND COALESCE(md.duration, 0) >= @minDuration AND md.duration > 0");
            parameters.Add(("@minDuration", minDuration));
        }

        if (query.MaxDuration is double maxDuration)
        {
            sql.Append(" AND COALESCE(md.duration, 0) > 0 AND md.duration <= @maxDuration");
            parameters.Add(("@maxDuration", maxDuration));
        }

        if (!string.IsNullOrWhiteSpace(query.Color))
        {
            var color = query.Color.Trim().ToLowerInvariant();
            switch (color)
            {
                case "dark":
                    sql.Append(" AND COALESCE(md.width, 0) > 0 AND md.brightness <= 0.28");
                    break;
                case "light":
                    sql.Append(" AND COALESCE(md.width, 0) > 0 AND md.brightness >= 0.72");
                    break;
                default:
                    sql.Append(" AND md.color_bucket = @color");
                    parameters.Add(("@color", color));
                    break;
            }
        }

        sql.Append(" ORDER BY a.is_directory DESC, a.name COLLATE NOCASE ASC");

        var tagFilters = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Tag)) tagFilters.Add(query.Tag.Trim());
        if (query.Tags is not null)
        {
            foreach (var t in query.Tags)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                var trimmed = t.Trim();
                if (!tagFilters.Any(x => x.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                    tagFilters.Add(trimmed);
            }
        }

        var limit = Math.Clamp(query.Limit, 1, 5000);
        var hasTagFilter = tagFilters.Count > 0;
        if (!hasTagFilter) sql.Append(" LIMIT @limit");

        var results = new List<AssetItem>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql.ToString();
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        if (!hasTagFilter) cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var meta = new AssetMetadata
            {
                RelativePath = reader.GetString(0),
                Tags = ParseTags(reader.GetString(7)),
                Note = reader.GetString(8),
                Rating = reader.GetInt32(9),
                AiProcessedUtc = ParseOptionalDate(reader.IsDBNull(17) ? null : reader.GetString(17)),
                ReversePrompt = reader.IsDBNull(18) ? "" : reader.GetString(18)
            };

            if (hasTagFilter)
            {
                var tagOk = query.TagMatchAny
                    ? tagFilters.Any(f => meta.Tags.Any(t => t.Equals(f, StringComparison.OrdinalIgnoreCase)))
                    : tagFilters.All(f => meta.Tags.Any(t => t.Equals(f, StringComparison.OrdinalIgnoreCase)));
                if (!tagOk) continue;
            }

            results.Add(new AssetItem
            {
                RelativePath = reader.GetString(0),
                Name = reader.GetString(1),
                Extension = reader.GetString(2),
                IsDirectory = reader.GetInt64(3) != 0,
                Size = reader.GetInt64(4),
                ModifiedUtc = ParseDate(reader.GetString(5)),
                CreatedUtc = ParseDate(reader.GetString(6)),
                Tags = meta.Tags,
                Note = meta.Note,
                Rating = meta.Rating,
                Width = reader.GetInt32(10),
                Height = reader.GetInt32(11),
                Aspect = reader.GetDouble(12),
                ColorBucket = reader.GetString(13),
                DominantColor = reader.GetString(14),
                IsAi = reader.GetInt64(15) != 0,
                AiModel = reader.GetString(16),
                AiProcessedUtc = ParseOptionalDate(reader.IsDBNull(17) ? null : reader.GetString(17)),
                ReversePrompt = reader.IsDBNull(18) ? "" : reader.GetString(18)
            });

            if (results.Count >= limit) break;
        }

        return results;
    }

    public LibraryStats GetStats()
    {
        using var conn = Open();
        long files = 0, dirs = 0, bytes = 0, metas = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT
                    SUM(CASE WHEN is_directory = 0 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN is_directory = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN is_directory = 0 THEN size ELSE 0 END)
                FROM assets;
                """;
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                files = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                dirs = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                bytes = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM metadata;";
            metas = Convert.ToInt64(cmd.ExecuteScalar() ?? 0);
        }
        return new LibraryStats
        {
            RootPath = _paths.RootPath,
            FileCount = (int)files,
            DirectoryCount = (int)dirs,
            MetadataCount = (int)metas,
            TotalBytes = bytes
        };
    }

    // ---------- 操作审计 ----------

    public void AddAudit(string actor, string action, string? relativePath, string? detail)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO audit_log(ts_utc, actor, action, relative_path, detail)
            VALUES($ts, $actor, $action, $rel, $detail);
            """;
        cmd.Parameters.AddWithValue("$ts", FormatDate(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("$actor", actor ?? "");
        cmd.Parameters.AddWithValue("$action", action ?? "");
        cmd.Parameters.AddWithValue("$rel", (object?)relativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>批量写入同一条操作的审计记录，共用一次连接与事务。</summary>
    public void AddAudits(string actor, string action, IReadOnlyList<(string RelativePath, string? Detail)> entries)
    {
        if (entries.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO audit_log(ts_utc, actor, action, relative_path, detail)
            VALUES($ts, $actor, $action, $rel, $detail);
            """;
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
        var pActor = cmd.Parameters.Add("$actor", SqliteType.Text);
        var pAction = cmd.Parameters.Add("$action", SqliteType.Text);
        var pRel = cmd.Parameters.Add("$rel", SqliteType.Text);
        var pDetail = cmd.Parameters.Add("$detail", SqliteType.Text);
        var ts = FormatDate(DateTime.UtcNow);
        foreach (var entry in entries)
        {
            pTs.Value = ts;
            pActor.Value = actor ?? "";
            pAction.Value = action ?? "";
            pRel.Value = entry.RelativePath ?? "";
            pDetail.Value = (object?)entry.Detail ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<AuditEntry> GetAudit(int limit = 50)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, ts_utc, actor, action, relative_path, detail
            FROM audit_log ORDER BY id DESC LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 1000));
        var list = new List<AuditEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AuditEntry
            {
                Id = reader.GetInt64(0),
                TimestampUtc = ParseDate(reader.GetString(1)),
                Actor = reader.GetString(2),
                Action = reader.GetString(3),
                RelativePath = reader.IsDBNull(4) ? null : reader.GetString(4),
                Detail = reader.IsDBNull(5) ? null : reader.GetString(5)
            });
        }
        return list;
    }

    // ---------- 键值设置（智能文件夹等） ----------

    public string? GetSetting(string key)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = @key;";
        cmd.Parameters.AddWithValue("@key", key);
        var result = cmd.ExecuteScalar();
        return result is null || result is DBNull ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    public void SetSetting(string key, string value)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO settings(key, value) VALUES(@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.ExecuteNonQuery();
    }

    public void DeleteSetting(string key)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM settings WHERE key = @key;";
        cmd.Parameters.AddWithValue("@key", key);
        cmd.ExecuteNonQuery();
    }

    // ---------- 标签管理 ----------

    /// <summary>统计库内所有标签及其使用次数（忽略大小写，保留首次出现的写法）。</summary>
    public Dictionary<string, int> GetTagCounts()
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in GetAllMetadata().Values)
        {
            foreach (var tag in meta.Tags)
            {
                if (string.IsNullOrWhiteSpace(tag)) continue;
                result[tag] = result.TryGetValue(tag, out var count) ? count + 1 : 1;
            }
        }
        return result;
    }

    /// <summary>把所有资产中的 oldTag 重命名为 newTag（若 newTag 已存在则自动去重合并）。</summary>
    public int RenameTag(string oldTag, string newTag)
    {
        var from = (oldTag ?? "").Trim();
        var to = (newTag ?? "").Trim();
        if (from.Length == 0 || to.Length == 0 || from.Equals(to, StringComparison.OrdinalIgnoreCase)) return 0;
        return RewriteTags(tag => tag.Equals(from, StringComparison.OrdinalIgnoreCase) ? to : tag);
    }

    /// <summary>从所有资产中删除指定标签。</summary>
    public int DeleteTag(string tag)
    {
        var target = (tag ?? "").Trim();
        if (target.Length == 0) return 0;
        return RewriteTags(t => t.Equals(target, StringComparison.OrdinalIgnoreCase) ? null : t);
    }

    private int RewriteTags(Func<string, string?> transform)
    {
        var all = GetAllMetadata();
        var changed = 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var meta in all.Values)
        {
            var tags = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var modified = false;
            foreach (var tag in meta.Tags)
            {
                var mapped = transform(tag);
                if (mapped is null)
                {
                    modified = true;
                    continue;
                }
                if (!mapped.Equals(tag, StringComparison.Ordinal)) modified = true;
                if (seen.Add(mapped)) tags.Add(mapped);
            }
            if (!modified) continue;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE metadata SET tags = @tags, updated_utc = @u WHERE relative_path = @p;";
            cmd.Parameters.AddWithValue("@tags", JsonSerializer.Serialize(tags, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            cmd.Parameters.AddWithValue("@u", FormatDate(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@p", meta.RelativePath);
            cmd.ExecuteNonQuery();
            changed++;
        }
        tx.Commit();
        return changed;
    }

    // ---------- 库内回收站（最近删除） ----------

    public long AddTrashEntry(string originalRelativePath, string trashRelativePath, string name, bool isDirectory, long size)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO trash(original_relative_path, trash_relative_path, name, is_directory, size, deleted_utc)
            VALUES(@orig, @trash, @name, @dir, @size, @ts);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@orig", originalRelativePath);
        cmd.Parameters.AddWithValue("@trash", trashRelativePath);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@dir", isDirectory ? 1 : 0);
        cmd.Parameters.AddWithValue("@size", size);
        cmd.Parameters.AddWithValue("@ts", FormatDate(DateTime.UtcNow));
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    /// <summary>批量写入回收站记录，返回与输入顺序对应的记录 ID。</summary>
    public IReadOnlyList<long> AddTrashEntries(IReadOnlyList<(string OriginalRelativePath, string TrashRelativePath, string Name, bool IsDirectory, long Size)> entries)
    {
        var ids = new List<long>(entries.Count);
        if (entries.Count == 0) return ids;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO trash(original_relative_path, trash_relative_path, name, is_directory, size, deleted_utc)
            VALUES(@orig, @trash, @name, @dir, @size, @ts);
            SELECT last_insert_rowid();
            """;
        var pOrig = cmd.Parameters.Add("@orig", SqliteType.Text);
        var pTrash = cmd.Parameters.Add("@trash", SqliteType.Text);
        var pName = cmd.Parameters.Add("@name", SqliteType.Text);
        var pDir = cmd.Parameters.Add("@dir", SqliteType.Integer);
        var pSize = cmd.Parameters.Add("@size", SqliteType.Integer);
        var pTs = cmd.Parameters.Add("@ts", SqliteType.Text);
        var ts = FormatDate(DateTime.UtcNow);
        foreach (var e in entries)
        {
            pOrig.Value = e.OriginalRelativePath;
            pTrash.Value = e.TrashRelativePath;
            pName.Value = e.Name;
            pDir.Value = e.IsDirectory ? 1 : 0;
            pSize.Value = e.Size;
            pTs.Value = ts;
            ids.Add(Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture));
        }
        tx.Commit();
        return ids;
    }

    public IReadOnlyList<TrashEntry> GetTrashEntries()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, original_relative_path, trash_relative_path, name, is_directory, size, deleted_utc
            FROM trash ORDER BY id DESC;
            """;
        var list = new List<TrashEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TrashEntry
            {
                Id = reader.GetInt64(0),
                OriginalRelativePath = reader.GetString(1),
                TrashRelativePath = reader.GetString(2),
                Name = reader.GetString(3),
                IsDirectory = reader.GetInt64(4) != 0,
                Size = reader.GetInt64(5),
                DeletedUtc = ParseDate(reader.GetString(6))
            });
        }
        return list;
    }

    public void RemoveTrashEntry(long id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM trash WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    // ---------- 全量资产 / 文件 ID / 哈希缓存 ----------

    public IReadOnlyList<AssetRecord> GetAllAssets()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT relative_path, name, extension, is_directory, size, modified_utc, created_utc
            FROM assets ORDER BY relative_path;
            """;
        var list = new List<AssetRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadAsset(reader));
        return list;
    }

    public Dictionary<string, string> GetAllFileLinks()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT relative_path, file_identity FROM file_links;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    public void SetFileLink(string relativePath, string? fileIdentity)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) return;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(fileIdentity))
        {
            cmd.CommandText = "DELETE FROM file_links WHERE relative_path = @rel COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("@rel", rel);
        }
        else
        {
            cmd.CommandText = "INSERT OR REPLACE INTO file_links(relative_path, file_identity) VALUES(@rel, @identity);";
            cmd.Parameters.AddWithValue("@rel", rel);
            cmd.Parameters.AddWithValue("@identity", fileIdentity);
        }
        cmd.ExecuteNonQuery();
    }

    public Dictionary<string, FileHashRecord> GetAllHashRecords()
    {
        var result = new Dictionary<string, FileHashRecord>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT relative_path, size, modified_ticks, sha256, dhash, updated_utc FROM asset_hashes;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var record = new FileHashRecord
            {
                RelativePath = reader.GetString(0),
                Size = reader.GetInt64(1),
                ModifiedTicks = reader.GetInt64(2),
                Sha256 = reader.IsDBNull(3) ? null : reader.GetString(3),
                DHash = reader.IsDBNull(4) ? null : reader.GetString(4),
                UpdatedUtc = ParseDate(reader.GetString(5))
            };
            result[record.RelativePath] = record;
        }
        return result;
    }

    public void UpsertHashRecords(IEnumerable<FileHashRecord> records)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO asset_hashes(relative_path, size, modified_ticks, sha256, dhash, updated_utc)
            VALUES($p, $s, $m, $sha, $dh, $u)
            ON CONFLICT(relative_path) DO UPDATE SET
                size = excluded.size,
                modified_ticks = excluded.modified_ticks,
                sha256 = excluded.sha256,
                dhash = excluded.dhash,
                updated_utc = excluded.updated_utc;
            """;
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pM = cmd.Parameters.Add("$m", SqliteType.Integer);
        var pSha = cmd.Parameters.Add("$sha", SqliteType.Text);
        var pDh = cmd.Parameters.Add("$dh", SqliteType.Text);
        var pU = cmd.Parameters.Add("$u", SqliteType.Text);
        foreach (var r in records)
        {
            pP.Value = r.RelativePath;
            pS.Value = r.Size;
            pM.Value = r.ModifiedTicks;
            pSha.Value = (object?)r.Sha256 ?? DBNull.Value;
            pDh.Value = (object?)r.DHash ?? DBNull.Value;
            pU.Value = FormatDate(r.UpdatedUtc);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---------- 媒体 / AI / 色彩索引 ----------

    private static AssetMediaRecord ReadMedia(SqliteDataReader reader) => new()
    {
        RelativePath = reader.GetString(0),
        Size = reader.GetInt64(1),
        ModifiedUtc = ParseDate(reader.GetString(2)),
        Width = reader.GetInt32(3),
        Height = reader.GetInt32(4),
        Aspect = reader.GetDouble(5),
        DurationSeconds = reader.GetDouble(6),
        IsAi = reader.GetInt64(7) != 0,
        AiProvider = reader.GetString(8),
        AiModel = reader.GetString(9),
        AiPositivePrompt = reader.GetString(10),
        AiNegativePrompt = reader.GetString(11),
        AiSampler = reader.GetString(12),
        AiScheduler = reader.GetString(13),
        AiSeed = reader.GetString(14),
        DominantColor = reader.GetString(15),
        ColorBucket = reader.GetString(16),
        Brightness = reader.GetDouble(17),
        UpdatedUtc = ParseDate(reader.GetString(18))
    };

    private const string MediaSelectColumns = """
        relative_path, size, modified_utc, width, height, aspect, duration, is_ai,
        ai_provider, ai_model, ai_prompt, ai_negative, ai_sampler, ai_scheduler, ai_seed,
        dominant_color, color_bucket, brightness, updated_utc
        """;

    public AssetMediaRecord? GetMedia(string relativePath)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {MediaSelectColumns} FROM asset_media WHERE relative_path = @rel COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("@rel", rel);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMedia(reader) : null;
    }

    public Dictionary<string, AssetMediaRecord> GetMediaForPaths(IEnumerable<string> relativePaths)
    {
        var result = new Dictionary<string, AssetMediaRecord>(StringComparer.OrdinalIgnoreCase);
        var paths = relativePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(LibraryPaths.NormalizeRelative)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0) return result;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        const int chunk = 400;
        for (var offset = 0; offset < paths.Count; offset += chunk)
        {
            var slice = paths.Skip(offset).Take(chunk).ToList();
            cmd.Parameters.Clear();
            var names = new List<string>();
            for (var i = 0; i < slice.Count; i++)
            {
                var name = "@p" + i;
                names.Add(name);
                cmd.Parameters.AddWithValue(name, slice[i]);
            }
            cmd.CommandText = $"SELECT {MediaSelectColumns} FROM asset_media WHERE relative_path COLLATE NOCASE IN ({string.Join(", ", names)});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var record = ReadMedia(reader);
                result[record.RelativePath] = record;
            }
        }
        return result;
    }

    public IReadOnlyList<AssetMediaRecord> GetAllMedia()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {MediaSelectColumns} FROM asset_media;";
        var list = new List<AssetMediaRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadMedia(reader));
        return list;
    }

    public IReadOnlyList<AssetRecord> GetAssetsNeedingMediaIndex(IReadOnlyCollection<string> extensions)
    {
        if (extensions.Count == 0) return Array.Empty<AssetRecord>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        var extNames = new List<string>();
        var index = 0;
        foreach (var ext in extensions)
        {
            var name = "@mext" + index++;
            extNames.Add(name);
            cmd.Parameters.AddWithValue(name, ext.Trim().TrimStart('.').ToLowerInvariant());
        }
        cmd.CommandText = $"""
            SELECT a.relative_path, a.name, a.extension, a.is_directory, a.size, a.modified_utc, a.created_utc
            FROM assets a
            LEFT JOIN asset_media md ON md.relative_path = a.relative_path
            WHERE a.is_directory = 0
              AND a.extension IN ({string.Join(", ", extNames)})
              AND (md.relative_path IS NULL OR md.size <> a.size OR md.modified_utc <> a.modified_utc)
            ORDER BY a.relative_path;
            """;
        var list = new List<AssetRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadAsset(reader));
        return list;
    }

    public void UpsertMediaRecords(IEnumerable<AssetMediaRecord> records)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO asset_media(
                relative_path, size, modified_utc, width, height, aspect, duration, is_ai,
                ai_provider, ai_model, ai_prompt, ai_negative, ai_sampler, ai_scheduler, ai_seed,
                dominant_color, color_bucket, brightness, updated_utc)
            VALUES($p, $s, $mu, $w, $h, $a, $dur, $ai,
                   $prov, $model, $prompt, $neg, $sampler, $scheduler, $seed,
                   $color, $bucket, $bright, $u)
            ON CONFLICT(relative_path) DO UPDATE SET
                size = excluded.size,
                modified_utc = excluded.modified_utc,
                width = excluded.width,
                height = excluded.height,
                aspect = excluded.aspect,
                duration = excluded.duration,
                is_ai = excluded.is_ai,
                ai_provider = excluded.ai_provider,
                ai_model = excluded.ai_model,
                ai_prompt = excluded.ai_prompt,
                ai_negative = excluded.ai_negative,
                ai_sampler = excluded.ai_sampler,
                ai_scheduler = excluded.ai_scheduler,
                ai_seed = excluded.ai_seed,
                dominant_color = excluded.dominant_color,
                color_bucket = excluded.color_bucket,
                brightness = excluded.brightness,
                updated_utc = excluded.updated_utc;
            """;
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pMu = cmd.Parameters.Add("$mu", SqliteType.Text);
        var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
        var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
        var pA = cmd.Parameters.Add("$a", SqliteType.Real);
        var pDur = cmd.Parameters.Add("$dur", SqliteType.Real);
        var pAi = cmd.Parameters.Add("$ai", SqliteType.Integer);
        var pProv = cmd.Parameters.Add("$prov", SqliteType.Text);
        var pModel = cmd.Parameters.Add("$model", SqliteType.Text);
        var pPrompt = cmd.Parameters.Add("$prompt", SqliteType.Text);
        var pNeg = cmd.Parameters.Add("$neg", SqliteType.Text);
        var pSampler = cmd.Parameters.Add("$sampler", SqliteType.Text);
        var pScheduler = cmd.Parameters.Add("$scheduler", SqliteType.Text);
        var pSeed = cmd.Parameters.Add("$seed", SqliteType.Text);
        var pColor = cmd.Parameters.Add("$color", SqliteType.Text);
        var pBucket = cmd.Parameters.Add("$bucket", SqliteType.Text);
        var pBright = cmd.Parameters.Add("$bright", SqliteType.Real);
        var pU = cmd.Parameters.Add("$u", SqliteType.Text);
        foreach (var r in records)
        {
            pP.Value = r.RelativePath;
            pS.Value = r.Size;
            pMu.Value = FormatDate(r.ModifiedUtc);
            pW.Value = r.Width;
            pH.Value = r.Height;
            pA.Value = r.Aspect;
            pDur.Value = r.DurationSeconds;
            pAi.Value = r.IsAi ? 1 : 0;
            pProv.Value = r.AiProvider;
            pModel.Value = r.AiModel;
            pPrompt.Value = r.AiPositivePrompt;
            pNeg.Value = r.AiNegativePrompt;
            pSampler.Value = r.AiSampler;
            pScheduler.Value = r.AiScheduler;
            pSeed.Value = r.AiSeed;
            pColor.Value = r.DominantColor;
            pBucket.Value = r.ColorBucket;
            pBright.Value = r.Brightness;
            pU.Value = FormatDate(r.UpdatedUtc);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<string> GetDistinctAiModels()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT ai_model FROM asset_media WHERE ai_model <> '' ORDER BY ai_model COLLATE NOCASE LIMIT 200;";
        var list = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }

    public IReadOnlyList<string> GetDistinctAiProviders()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT ai_provider FROM asset_media WHERE ai_provider <> '' ORDER BY ai_provider COLLATE NOCASE LIMIT 100;";
        var list = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }
}
