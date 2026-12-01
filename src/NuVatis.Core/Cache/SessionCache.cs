using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace NuVatis.Cache;

internal sealed class SessionCache {
    internal const string GenerationKey = ".nuvatis.cache.generation";
    private static readonly ConditionalWeakTable<ICacheProvider, SessionCache> Providers = new();
    private readonly ConcurrentDictionary<string, NamespaceState> _namespaces = new(StringComparer.Ordinal);

    internal static SessionCache For(ICacheProvider provider) => Providers.GetValue(provider, _ => new());

    internal Read? Get(ICacheProvider provider, string namespaceName, string key, out object? value) {
        var state = _namespaces.GetOrAdd(namespaceName, _ => new());
        lock (state) {
            value = null;
            if (state.Disabled) return null;

            if (provider.Get(namespaceName, GenerationKey) is not string generation) {
                generation = Guid.NewGuid().ToString("N");
                provider.Put(namespaceName, GenerationKey, generation);
            }

            // An overlapping write can only publish into the generation it originally read.
            var storageKey = $"{generation}:{key}";
            value = provider.Get(namespaceName, storageKey);
            return value is null ? new Read(provider, state, namespaceName, storageKey, generation) : null;
        }
    }

    internal void Invalidate(ICacheProvider provider, string namespaceName) {
        var state = _namespaces.GetOrAdd(namespaceName, _ => new());
        lock (state) {
            try {
                provider.Flush(namespaceName);
                state.Disabled = false;
            } catch {
                state.Disabled = true;
                throw;
            }
        }
    }

    internal readonly record struct Read(ICacheProvider Provider, NamespaceState State, string NamespaceName, string Key, string Generation) {
        internal void Put(object value) {
            lock (State) {
                if (!State.Disabled && Provider.Get(NamespaceName, GenerationKey) is string generation
                    && generation == Generation) {
                    Provider.Put(NamespaceName, Key, value);
                }
            }
        }
    }

    internal sealed class NamespaceState {
        internal bool Disabled;
    }
}
