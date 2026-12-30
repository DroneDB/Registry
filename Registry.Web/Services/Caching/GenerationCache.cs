using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;

namespace Registry.Web.Services.Caching;

/// <summary>
/// Process-wide store of records that are read often and must not outlive a change of this process. A record is kept
/// for the expiration of the cache; <see cref="Invalidate"/> drops it at once. Each invalidation bumps a generation of
/// the key; a record is stored with the generation it was loaded at and served only while that generation is current,
/// so a load that read the database before a change cannot put the old record back, even when the invalidation lands
/// between its check and its write. Readers that miss at the same time share one load, that of the first of them; a
/// reader that comes after an invalidation never gets a load that started before it.
/// </summary>
/// <typeparam name="TValue">The record kept under a key (null is a record too when the type allows it).</typeparam>
public class GenerationCache<TValue>
{
    private readonly IMemoryCache _cache;
    private readonly string _keyPrefix;
    private readonly TimeSpan _expiration;
    private readonly ConcurrentDictionary<string, long> _generations = new();

    // The loads in progress, each one there only while it runs
    private readonly ConcurrentDictionary<(string Key, long Generation), TaskCompletionSource<TValue>> _loads = new();

    /// <summary>Creates a cache of records in <paramref name="cache"/>.</summary>
    /// <param name="cache">The memory cache that holds the records.</param>
    /// <param name="keyPrefix">What keeps the keys of this cache apart from the other keys of the memory cache.</param>
    /// <param name="expiration">How long a record is served; zero or less loads it every time, for each reader.</param>
    public GenerationCache(IMemoryCache cache, string keyPrefix, TimeSpan expiration)
    {
        _cache = cache;
        _keyPrefix = keyPrefix;
        _expiration = expiration;
    }

    // A record and the generation of its key it was loaded at
    private sealed record Entry(TValue Value, long Generation);

    /// <summary>The record of <paramref name="key"/>, loaded with <paramref name="load"/> when none is current.</summary>
    /// <remarks>
    /// Only the reader that starts a load runs its <paramref name="load"/>, and it awaits it to the end, so what the load
    /// uses of the request of that reader stays alive. The readers that wait for it get its failure too, which is not
    /// kept: the next reader loads again. A cancelled load says that its own request ended, nothing about the record, so
    /// the readers that waited for it start another one.
    /// </remarks>
    /// <param name="key">The key of the record.</param>
    /// <param name="load">Reads the record from its source.</param>
    /// <returns>The record.</returns>
    public async Task<TValue> GetOrLoadAsync(string key, Func<Task<TValue>> load)
    {
        if (_expiration <= TimeSpan.Zero)
            return await load();

        while (true)
        {
            var generation = GenerationOf(key);
            if (Current(key, generation) is { } cached)
                return cached.Value;

            // The waiting requests continue on their own threads, not one after the other on the thread of the load
            var own = new TaskCompletionSource<TValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = _loads.GetOrAdd((key, generation), own);
            if (running == own)
            {
                var loading = LoadAsync(key, generation, load);
                try
                {
                    return await loading;
                }
                finally
                {
                    own.SetFromTask(loading);
                    // This reader reports a failure; without a waiter nobody would observe the one of the shared task
                    _ = own.Task.Exception;
                }
            }

            try
            {
                return await running.Task;
            }
            catch (OperationCanceledException)
            {
                // Read again: the cancelled load is no longer in the table
            }
        }
    }

    private async Task<TValue> LoadAsync(string key, long generation, Func<Task<TValue>> load)
    {
        try
        {
            // A load that ended between the miss of this reader and its place in the table has stored the record
            if (Current(key, generation) is { } cached)
                return cached.Value;

            var value = await load();

            // A load that an invalidation overtook stores nothing; one that the invalidation overtakes between this
            // check and the write stores its old generation, which no read serves
            if (GenerationOf(key) == generation)
                _cache.Set(_keyPrefix + key, new Entry(value, generation), _expiration);

            return value;
        }
        finally
        {
            _loads.TryRemove((key, generation), out _);
        }
    }

    private Entry? Current(string key, long generation) =>
        _cache.TryGetValue(_keyPrefix + key, out Entry? cached) && cached?.Generation == generation ? cached : null;

    /// <summary>Changes every time the record of the key is invalidated.</summary>
    public long GenerationOf(string key) => _generations.GetValueOrDefault(key);

    /// <summary>Drops the record of the key: the next read loads it again.</summary>
    public void Invalidate(string key)
    {
        _generations.AddOrUpdate(key, 1, (_, g) => g + 1);
        _cache.Remove(_keyPrefix + key);
    }
}
