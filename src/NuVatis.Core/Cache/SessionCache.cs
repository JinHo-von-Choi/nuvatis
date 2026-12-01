using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace NuVatis.Cache;

internal sealed class SessionCache {
    private const string GenerationNamespacePrefix = ".nuvatis.cache.generations.";
    private const string GenerationKey = "generation";
    private static readonly CacheConfig GenerationConfig = new() { Size = 1 };
    private static readonly ConditionalWeakTable<ICacheProvider, SessionCache> Providers = new();
    private readonly ConcurrentDictionary<string, NamespaceState> _namespaces = new(StringComparer.Ordinal);

    internal static SessionCache For(ICacheProvider provider) => Providers.GetValue(provider, _ => new());

    internal Read? Get(ICacheProvider provider, string namespaceName, string key, out object? value,
        ILogger? logger = null) {
        value = null;
        if (namespaceName.StartsWith(GenerationNamespacePrefix, StringComparison.Ordinal)) return null;

        var state = _namespaces.GetOrAdd(namespaceName, name => new(name));
        lock (state) {
            if (state.Disabled) return null;

            try {
                state.EnsureRegistered(provider);
                var generation = provider.Get(state.GenerationNamespace, GenerationKey) as string
                                 ?? AdvanceGeneration(provider, state.GenerationNamespace);

                // An overlapping write can only publish into the generation it originally read.
                var storageKey = $"{generation}:{key}";
                value = provider.Get(namespaceName, storageKey);
                return value is null ? new Read(provider, state, namespaceName, storageKey, generation, logger) : null;
            } catch (Exception error) {
                logger?.LogDebug("Second-level cache read failed ({ErrorType}).", error.GetType().Name);
                return null;
            }
        }
    }

    internal void Invalidate(ICacheProvider provider, string namespaceName) {
        if (namespaceName.StartsWith(GenerationNamespacePrefix, StringComparison.Ordinal)) return;

        var state = _namespaces.GetOrAdd(namespaceName, name => new(name));
        lock (state) {
            try {
                try {
                    state.EnsureRegistered(provider);
                    AdvanceGeneration(provider, state.GenerationNamespace);
                } catch {
                    provider.Flush(state.GenerationNamespace);
                } finally {
                    provider.Flush(namespaceName);
                }
                state.Disabled = false;
            } catch {
                state.Disabled = true;
                throw;
            }
        }
    }

    private static string AdvanceGeneration(ICacheProvider provider, string generationNamespace) {
        var generation = Guid.NewGuid().ToString("N");
        provider.Put(generationNamespace, GenerationKey, generation);
        return generation;
    }

    internal readonly record struct Read(ICacheProvider Provider, NamespaceState State, string NamespaceName,
        string Key, string Generation, ILogger? Logger) {
        internal void Put(object value) {
            lock (State) {
                if (State.Disabled) return;

                try {
                    var generation = Provider.Get(State.GenerationNamespace, GenerationKey) as string;
                    if (generation == Generation) Provider.Put(NamespaceName, Key, value);
                } catch (Exception error) {
                    Logger?.LogDebug("Second-level cache write failed ({ErrorType}).", error.GetType().Name);
                }
            }
        }
    }

    internal sealed class NamespaceState(string namespaceName) {
        internal string GenerationNamespace { get; } = GenerationNamespacePrefix + namespaceName;
        internal bool Disabled;
        private bool _registered;

        internal void EnsureRegistered(ICacheProvider provider) {
            if (_registered) return;
            provider.RegisterNamespace(GenerationNamespace, GenerationConfig);
            _registered = true;
        }
    }
}
