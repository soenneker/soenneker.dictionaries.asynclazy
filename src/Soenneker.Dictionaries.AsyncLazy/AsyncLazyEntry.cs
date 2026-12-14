using System.Threading.Tasks;

namespace Soenneker.Dictionaries.AsyncLazy;

internal sealed class AsyncLazyEntry<TValue>
{
    internal ValueTask<TValue> Value;
    internal bool Initialized;
}
