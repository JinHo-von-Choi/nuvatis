using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace NuVatis.Cache;

internal sealed class SessionCache {
    private const string GenerationNamespace = ".nuvatis.cache.generations";
    private static readonly ConditionalWeakTable<ICacheProvider, SessionCache> Providers = new();
    private readonly ConcurrentDictionary<string, NamespaceState> _namespaces = new(StringComparer.Ordinal);

    private SessionCache(ICacheProvider provider) =>
        provider.RegisterNamespace(GenerationNamespace, new CacheConfig());

    internal static SessionCache For(ICacheProvider provider) => Providers.GetValue(provider, p => new(p));

    internal Read? Get(ICacheProvider provider, string namespaceName, string key, out object? value) {
        var state = _namespaces.GetOrAdd(namespaceName, _ => new());
        lock (state) {
            value = null;
            if (state.Disabled) return null;

            var generation = provider.Get(GenerationNamespace, namespaceName) as string
                             ?? AdvanceGeneration(provider, namespaceName);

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
                AdvanceGeneration(provider, namespaceName);
                provider.Flush(namespaceName);
                state.Disabled = false;
            } catch {
                state.Disabled = true;
                throw;
            }
        }
    }

    private static string AdvanceGeneration(ICacheProvider provider, string namespaceName) {
        var generation = Guid.NewGuid().ToString("N");
        provider.Put(GenerationNamespace, namespaceName, generation);
        return generation;
    }

    internal readonly record struct Read(ICacheProvider Provider, NamespaceState State, string NamespaceName, string Key, string Generation) {
        internal void Put(object value) {
            lock (State) {
                if (!State.Disabled && Provider.Get(GenerationNamespace, NamespaceName) is string generation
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
