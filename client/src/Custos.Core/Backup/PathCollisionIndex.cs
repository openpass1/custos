using Microsoft.Data.Sqlite;

namespace Custos.Core.Backup;

/// <summary>Records the first spelling in a destination's namespace during a streaming preflight.
/// A large scan spills to a private, temporary SQLite database which disappears when the handle closes.</summary>
public sealed class PathCollisionIndex(IEqualityComparer<string> names, bool mergeEquivalentDirectories = false) : IDisposable
{
    private const int MemoryNames = 16384;
    private readonly Dictionary<string, Entry> _first = new(names);
    private SqliteConnection? _database;
    private SqliteTransaction? _transaction;
    private SqliteCommand? _lookup;
    private SqliteCommand? _insert;

    public sealed record Entry(string Logical, string Original, bool Directory);

    /// <summary>A conflicting entry, or null when the name is free or two source trees share the same directory.</summary>
    public Entry? Check(string logical, string original, bool directory)
    {
        Entry? previous;
        if (_database is null && _first.Count < MemoryNames)
        {
            if (!_first.TryGetValue(logical, out previous))
            {
                _first.Add(logical, new Entry(logical, original, directory));
                return null;
            }
        }
        else
        {
            if (_database is null)
            {
                Spill();
            }

            previous = Lookup(logical);
            if (previous is null)
            {
                Insert(new Entry(logical, original, directory));
                return null;
            }
        }

        // An archive uses the engine's logical directory identity. A disk may need a distinct
        // physical spelling to preserve the names of two directories on a case-sensitive source.
        return directory && previous.Directory
            && (mergeEquivalentDirectories || string.Equals(logical, previous.Logical, StringComparison.Ordinal)) ? null : previous;
    }

    private Entry? Lookup(string logical)
    {
        _lookup!.Parameters["$hash"].Value = names.GetHashCode(logical);
        using var reader = _lookup.ExecuteReader();
        while (reader.Read())
        {
            string spelling = reader.GetString(0);
            if (names.Equals(logical, spelling))
            {
                return new Entry(spelling, reader.GetString(1), reader.GetBoolean(2));
            }
        }

        return null;
    }

    private void Insert(Entry item)
    {
        _insert!.Parameters["$hash"].Value = names.GetHashCode(item.Logical);
        _insert.Parameters["$logical"].Value = item.Logical;
        _insert.Parameters["$original"].Value = item.Original;
        _insert.Parameters["$directory"].Value = item.Directory;
        _insert.ExecuteNonQuery();
    }

    private void Spill()
    {
        // SQLite opens an anonymous temporary database for an empty filename, including under concurrent agents.
        _database = new SqliteConnection("Data Source=;Pooling=False");
        _database.Open();
        _transaction = _database.BeginTransaction();
        using var schema = _database.CreateCommand();
        schema.Transaction = _transaction;
        schema.CommandText = """
            CREATE TABLE names(hash INTEGER, logical TEXT, original TEXT, directory INTEGER);
            CREATE INDEX name_hash ON names(hash);
            """;
        schema.ExecuteNonQuery();
        _lookup = _database.CreateCommand();
        _lookup.Transaction = _transaction;
        _lookup.CommandText = "SELECT logical, original, directory FROM names WHERE hash=$hash";
        _lookup.Parameters.Add("$hash", SqliteType.Integer);
        _insert = _database.CreateCommand();
        _insert.Transaction = _transaction;
        _insert.CommandText = "INSERT INTO names VALUES($hash, $logical, $original, $directory)";
        _insert.Parameters.Add("$hash", SqliteType.Integer);
        _insert.Parameters.Add("$logical", SqliteType.Text);
        _insert.Parameters.Add("$original", SqliteType.Text);
        _insert.Parameters.Add("$directory", SqliteType.Integer);
        foreach (var item in _first.Values)
        {
            Insert(item);
        }

        _first.Clear();
    }

    public void Dispose()
    {
        _lookup?.Dispose();
        _insert?.Dispose();
        _transaction?.Dispose();
        _database?.Dispose();
    }
}
