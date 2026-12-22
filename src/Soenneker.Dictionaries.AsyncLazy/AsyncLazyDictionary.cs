using Soenneker.Extensions.ValueTask;
using Soenneker.Extensions.Task;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Dictionaries.AsyncLazy.Abstract;

namespace Soenneker.Dictionaries.AsyncLazy;

/// <inheritdoc cref="IAsyncLazyDictionary{TKey, TValue}" />
public sealed class AsyncLazyDictionary<TKey, TValue> : IAsyncLazyDictionary<TKey, TValue> where TKey : notnull
{
    private Dictionary<TKey, AsyncLazyEntry<TValue>>? _entries;
    private readonly Lock _lifecycleLock = new();
    private bool _disposed;

    public ValueTask<TValue> Get(TKey key, Func<CancellationToken, ValueTask<TValue>> factory, CancellationToken cancellationToken = default)
    {
        try
        {
            ValueTask<TValue> value;
            lock (_lifecycleLock)
            {
                ThrowIfDisposed();

                Dictionary<TKey, AsyncLazyEntry<TValue>> entries = _entries ?? CreateEntries();
                if (!entries.TryGetValue(key, out AsyncLazyEntry<TValue>? entry))
                {
                    // Publish before invoking user code so recursive calls see the in-progress entry.
                    entry = new AsyncLazyEntry<TValue>();
                    entries.Add(key, entry);
                    entry.Value = CreateValue(key, entry, factory, cancellationToken).Preserve();
                    entry.Initialized = true;
                }
                else if (!entry.Initialized)
                {
                    throw new InvalidOperationException("A value factory cannot recursively request its own key.");
                }

                value = entry.Value;
            }

            // Preserve keeps synchronous results inline and asynchronous results safe for multiple waiters.
            if (value.IsCompleted || !cancellationToken.CanBeCanceled)
                return value;

            return new ValueTask<TValue>(value.AsTask().WaitAsync(cancellationToken));
        }
        catch (Exception error)
        {
            return ValueTask.FromException<TValue>(error);
        }
    }

    private Dictionary<TKey, AsyncLazyEntry<TValue>> CreateEntries() => _entries = new();

    private async ValueTask<TValue> CreateValue(TKey key, AsyncLazyEntry<TValue> entry, Func<CancellationToken, ValueTask<TValue>> factory,
        CancellationToken cancellationToken)
    {
        try
        {
            return await factory(cancellationToken).NoSync();
        }
        catch
        {
            lock (_lifecycleLock)
            {
                if (_entries is not null && _entries.TryGetValue(key, out AsyncLazyEntry<TValue>? current) && ReferenceEquals(current, entry))
                    _entries.Remove(key, out _);
            }

            throw;
        }
    }

    public async ValueTask Remove(TKey key, CancellationToken cancellationToken = default)
    {
        AsyncLazyEntry<TValue>? entry;

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (_entries is null)
            {
                ArgumentNullException.ThrowIfNull(key);
                return;
            }

            _entries.Remove(key, out entry);
        }

        if (entry is null || !entry.Initialized)
            return;

        TValue value;

        try
        {
            value = await entry.Value.NoSync();
        }
        catch
        {
            return; // A failed factory has no value to dispose.
        }

        await DisposeValue(value).NoSync();
    }

    public ValueTask DisposeAsync()
    {
        Dictionary<TKey, AsyncLazyEntry<TValue>>? entries;
        lock (_lifecycleLock)
        {
            _disposed = true;
            entries = _entries;
            _entries = null;
        }

        return entries is { Count: > 0 } ? DisposeEntries(entries) : default;
    }

    private static async ValueTask DisposeEntries(Dictionary<TKey, AsyncLazyEntry<TValue>> entries)
    {
        List<Exception>? failures = null;
        // Detached entries cannot be removed by a failing factory during enumeration.
        foreach (var pair in entries)
        {
            AsyncLazyEntry<TValue> entry = pair.Value;
            if (!entry.Initialized)
                continue;

            TValue value;

            try
            {
                value = entry.Value.IsCompletedSuccessfully ? entry.Value.Result : await entry.Value.NoSync();
            }
            catch
            {
                continue; // A failed factory has no value to dispose.
            }

            try
            {
                await DisposeValue(value).NoSync();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null)
            throw new AggregateException(failures);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AsyncLazyDictionary<TKey, TValue>));
    }

    private static ValueTask DisposeValue(TValue value)
    {
        if (value is IAsyncDisposable asyncDisposable)
            return asyncDisposable.DisposeAsync();

        if (value is IDisposable disposable)
            disposable.Dispose();

        return default;
    }
}
