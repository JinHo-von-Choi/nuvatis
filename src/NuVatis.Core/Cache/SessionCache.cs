using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace NuVatis.Cache;

internal sealed class SessionCache {
    private static readonly ConditionalWeakTable<ICacheProvider, SessionCache> Providers = new();
    private readonly ConcurrentDictionary<string, NamespaceState> _namespaces = new(StringComparer.Ordinal);

    internal static SessionCache For(ICacheProvider provider) => Providers.GetValue(provider, _ => new());

    internal Read? Get(ICacheProvider provider, string namespaceName, string key, out object? value) {
        var state = _namespaces.GetOrAdd(namespaceName, _ => new());
        lock (state) {
            value = state.Disabled ? null : provider.Get(namespaceName, key);
            return value is null && !state.Disabled ? new Read(provider, state, namespaceName, key, state.Version) : null;
        }
    }

    internal void Invalidate(ICacheProvider provider, string namespaceName) {
        var state = _namespaces.GetOrAdd(namespaceName, _ => new());
        lock (state) {
            state.Version++;
            try {
                provider.Flush(namespaceName);
                state.Disabled = false;
            } catch {
                state.Disabled = true;
                throw;
            }
        }
    }

    internal readonly record struct Read(ICacheProvider Provider, NamespaceState State, string NamespaceName, string Key, long Version) {
        internal void Put(object value) {
            lock (State) {
                if (!State.Disabled && State.Version == Version) Provider.Put(NamespaceName, Key, value);
            }
        }
    }

    internal sealed class NamespaceState {
        internal long Version;
        internal bool Disabled;
    }
}
