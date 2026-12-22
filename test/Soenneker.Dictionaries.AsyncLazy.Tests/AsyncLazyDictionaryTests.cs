using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Dictionaries.AsyncLazy.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class AsyncLazyDictionaryTests : HostedUnitTest
{
    private readonly AsyncLazyDictionary<string, int> _dictionary = new();

    public AsyncLazyDictionaryTests(Host host) : base(host)
    {
    }

    [Test]
    public async Task Removing_from_an_empty_dictionary_validates_keys_and_cancellation()
    {
        await using var dictionary = new AsyncLazyDictionary<string, int>();
        await dictionary.Remove("missing");
        await FluentActions.Awaiting(() => dictionary.Remove(null!).AsTask()).Should().ThrowAsync<ArgumentNullException>();
        dictionary.Remove("missing", new CancellationToken(true)).IsCanceled.Should().BeTrue();
        (await dictionary.Get("first", static _ => new ValueTask<int>(7))).Should().Be(7);
    }

    [Test]
    public async Task Disposal_waits_for_pending_factories_and_continues_after_failure()
    {
        var dictionary = new AsyncLazyDictionary<int, DisposableValue>();
        var failed = new TaskCompletionSource<DisposableValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<DisposableValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DisposableValue> first = dictionary.Get(1, _ => new ValueTask<DisposableValue>(failed.Task)).AsTask();
        Task<DisposableValue> second = dictionary.Get(2, _ => new ValueTask<DisposableValue>(pending.Task)).AsTask();

        ValueTask disposal = dictionary.DisposeAsync();
        disposal.IsCompleted.Should().BeFalse();
        await dictionary.DisposeAsync();
        failed.SetException(new InvalidOperationException());
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<InvalidOperationException>();
        pending.SetResult(new DisposableValue());
        await disposal;
        (await second).Disposed.Should().BeTrue();
    }

    [Test]
    public async Task Factory_can_resize_the_dictionary_before_returning(CancellationToken cancellationToken)
    {
        await using var dictionary = new AsyncLazyDictionary<int, int>();
        int first = await dictionary.Get(0, async token =>
        {
            for (int key = 1; key <= 256; key++)
                await dictionary.Get(key, static _ => new ValueTask<int>(1), token);

            return 42;
        }, cancellationToken);

        first.Should().Be(42);
        (await dictionary.Get(0, static _ => new ValueTask<int>(0), cancellationToken)).Should().Be(42);
    }

    [Test]
    public async Task Dispose_continues_after_a_value_throws(CancellationToken cancellationToken)
    {
        var dictionary = new AsyncLazyDictionary<string, DisposableValue>();
        var second = new DisposableValue();
        await dictionary.Get("first", _ => new ValueTask<DisposableValue>(new DisposableValue { Fail = true }), cancellationToken);
        await dictionary.Get("second", _ => new ValueTask<DisposableValue>(second), cancellationToken);

        Func<Task> dispose = () => dictionary.DisposeAsync().AsTask();
        await dispose.Should().ThrowAsync<AggregateException>();
        second.Disposed.Should().BeTrue();
    }

    [Test]
    public async ValueTask Get_ShouldReturnStoredValue_WhenCalledMultipleTimes(CancellationToken cancellationToken)
    {
        // Arrange
        string key = "test";
        int expectedValue = 42;
        Func<CancellationToken, ValueTask<int>> factory = _ => new ValueTask<int>(expectedValue);

        // Act
        int firstResult = await _dictionary.Get(key, factory, cancellationToken);
        int secondResult = await _dictionary.Get(key, factory, cancellationToken);

        // Assert
        firstResult.Should().Be(expectedValue);
        secondResult.Should().Be(expectedValue);
    }

    [Test]
    public async ValueTask Get_ShouldCallFactoryOnlyOnce_ForSameKey(CancellationToken cancellationToken)
    {
        // Arrange
        string key = "test";
        int counter = 0;
        Func<CancellationToken, ValueTask<int>> factory = _ =>
        {
            counter++;
            return new ValueTask<int>(42);
        };

        // Act
        _ = await _dictionary.Get(key, factory, cancellationToken);
        _ = await _dictionary.Get(key, factory, cancellationToken);

        // Assert
        counter.Should().Be(1);
    }

    [Test]
    public async ValueTask Remove_ShouldDeleteKey(CancellationToken cancellationToken)
    {
        // Arrange
        string key = "test";
        Func<CancellationToken, ValueTask<int>> factory = _ => new ValueTask<int>(42);
        _ = await _dictionary.Get(key, factory, cancellationToken);

        // Act
        await _dictionary.Remove(key, cancellationToken);
        Func<Task<int>> action = async () => await _dictionary.Get(key, _ => throw new InvalidOperationException(), cancellationToken);

        // Assert
        await action.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async ValueTask Dispose_ShouldPreventFurtherOperations(CancellationToken cancellationToken)
    {
        // Arrange
        string key = "test";
        Func<CancellationToken, ValueTask<int>> factory = _ => new ValueTask<int>(42);
        _ = await _dictionary.Get(key, factory, cancellationToken);

        // Act
        await _dictionary.DisposeAsync();
        Func<Task<int>> action = async () => await _dictionary.Get(key, factory, cancellationToken);

        // Assert
        await action.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Test]
    public async ValueTask Get_ShouldNotCallFactoryTwice_IfConcurrentCallsAreMade(CancellationToken cancellationToken)
    {
        // Arrange
        string key = "test";
        int counter = 0;
        Func<CancellationToken, ValueTask<int>> factory = _ =>
        {
            Interlocked.Increment(ref counter);
            return new ValueTask<int>(Task.Delay(100, cancellationToken: cancellationToken).ContinueWith(_ => 42));
        };

        // Act
        Task<int> task1 = _dictionary.Get(key, factory, cancellationToken).AsTask();
        Task<int> task2 = _dictionary.Get(key, factory, cancellationToken).AsTask();

        await Task.WhenAll(task1, task2);

        // Assert
        counter.Should().Be(1);
    }

    [Test]
    public async ValueTask Get_ShouldInitializeDifferentKeysConcurrently(CancellationToken cancellationToken)
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> first = _dictionary.Get("first", async _ =>
        {
            firstEntered.SetResult();
            await release.Task;
            return 1;
        }, cancellationToken).AsTask();

        Task<int> second = _dictionary.Get("second", async _ =>
        {
            secondEntered.SetResult();
            await release.Task;
            return 2;
        }, cancellationToken).AsTask();

        await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken: cancellationToken);
        release.SetResult();

        (await first).Should().Be(1);
        (await second).Should().Be(2);
    }

    [Test]
    public async ValueTask Remove_ShouldDisposeMaterializedValue(CancellationToken cancellationToken)
    {
        var dictionary = new AsyncLazyDictionary<string, DisposableValue>();
        var value = new DisposableValue();

        _ = await dictionary.Get("value", _ => new ValueTask<DisposableValue>(value), cancellationToken: cancellationToken);
        await dictionary.Remove("value", cancellationToken: cancellationToken);

        value.Disposed.Should().BeTrue();
        await dictionary.DisposeAsync();
    }

    [Test]
    public async Task Failed_factory_does_not_remove_replacement(CancellationToken cancellationToken)
    {
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> first = _dictionary.Get("retry", _ => new ValueTask<int>(pending.Task), cancellationToken).AsTask();
        Task removal = _dictionary.Remove("retry", cancellationToken).AsTask();
        (await _dictionary.Get("retry", _ => new ValueTask<int>(17), cancellationToken)).Should().Be(17);

        pending.SetException(new InvalidOperationException());
        await removal;
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<InvalidOperationException>();
        (await _dictionary.Get("retry", _ => throw new Exception(), cancellationToken)).Should().Be(17);
    }

    [Test]
    public async Task Cancelled_waiter_does_not_cancel_shared_value(CancellationToken cancellationToken)
    {
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> first = _dictionary.Get("shared", _ => new ValueTask<int>(pending.Task), cancellationToken).AsTask();
        using var waiter = new CancellationTokenSource();
        Task<int> second = _dictionary.Get("shared", _ => throw new Exception(), waiter.Token).AsTask();
        waiter.Cancel();
        await FluentActions.Awaiting(() => second).Should().ThrowAsync<OperationCanceledException>();

        pending.SetResult(42);
        (await first).Should().Be(42);
        (await _dictionary.Get("shared", _ => throw new Exception(), cancellationToken)).Should().Be(42);
    }

    private sealed class DisposableValue : IDisposable
    {
        internal bool Disposed { get; private set; }

        internal bool Fail { get; init; }

        public void Dispose()
        {
            Disposed = true;
            if (Fail)
                throw new InvalidOperationException();
        }
    }
}
