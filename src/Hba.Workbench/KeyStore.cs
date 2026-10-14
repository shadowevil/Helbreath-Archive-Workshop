using System.Collections.Generic;
using System.Linq;
using Hba.Core;

namespace Hba.Workbench;

// One 32-byte archive key held by this Workbench instance. The bytes never leave the process: they are
// not shown, logged, written to disk or returned over MCP; the Fingerprint stands in for them.
public sealed class StoredKey
{
    public string Id { get; }                       // "k1", "k2", ... per instance, never reused
    public string Name { get; internal set; }       // editable label; defaults to the keyfile's name
    public string Fingerprint { get; }              // first 16 hex chars of SHA-256(bytes), upper case
    public string? Source { get; }                  // the keyfile path it was loaded from, or null
    internal byte[] Bytes { get; }
    internal long LastUsed { get; set; }            // use tick; 0 = never used

    internal StoredKey(string id, string name, byte[] bytes, string? source)
    {
        Id = id;
        Name = name;
        Bytes = bytes;
        Source = source;
        Fingerprint = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];
    }
}

// The keys loaded in this Workbench instance, in memory only. A new instance starts empty and its
// keys are loaded again. Used on the UI thread.
public sealed class KeyStore
{
    private readonly List<StoredKey> _keys = new();
    private int _nextId = 1;
    private long _tick;

    public IReadOnlyList<StoredKey> All => _keys;

    public StoredKey? Find(string id) =>
        _keys.FirstOrDefault(k => string.Equals(k.Id, id, System.StringComparison.OrdinalIgnoreCase));

    // The stored key with exactly these bytes, if any.
    internal StoredKey? FindByBytes(byte[] bytes) =>
        _keys.FirstOrDefault(k => k.Bytes.AsSpan().SequenceEqual(bytes));

    // Adds a key. The same bytes already stored return the existing entry (Added = false); a
    // non-blank name fills it only if the existing name is empty. The default name is the source's
    // file name, else "key N".
    public (StoredKey Key, bool Added) Add(byte[] bytes, string? name, string? source)
    {
        if (bytes.Length != Format.AeadKeySize)
        {
            throw new System.ArgumentException($"a key must be {Format.AeadKeySize} bytes (got {bytes.Length}).", nameof(bytes));
        }
        var existing = FindByBytes(bytes);
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(name) && string.IsNullOrEmpty(existing.Name))
            {
                existing.Name = name.Trim();
                Changed?.Invoke();
            }
            return (existing, false);
        }
        int n = _nextId++;
        string label = !string.IsNullOrWhiteSpace(name) ? name.Trim()
            : !string.IsNullOrEmpty(source) ? System.IO.Path.GetFileName(source)
            : $"key {n}";
        var key = new StoredKey($"k{n}", label, (byte[])bytes.Clone(), source);
        _keys.Add(key);
        Changed?.Invoke();
        return (key, true);
    }

    // False if there is no such key; ArgumentException if the new name is blank.
    public bool Rename(string id, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new System.ArgumentException("a key name cannot be blank.", nameof(name));
        }
        var key = Find(id);
        if (key is null)
        {
            return false;
        }
        key.Name = name.Trim();
        Changed?.Invoke();
        return true;
    }

    public bool Remove(string id)
    {
        var key = Find(id);
        if (key is null)
        {
            return false;
        }
        _keys.Remove(key);
        Changed?.Invoke();
        return true;
    }

    // Most recently used first (never-used keys after, newest added first).
    internal IEnumerable<StoredKey> ByRecentUse() =>
        _keys.Select((k, i) => (k, i)).OrderByDescending(t => t.k.LastUsed).ThenByDescending(t => t.i).Select(t => t.k).ToList();

    internal void MarkUsed(StoredKey key) => key.LastUsed = ++_tick;

    // Raised after Add (when a key was added), Rename and Remove.
    public event System.Action? Changed;
}
