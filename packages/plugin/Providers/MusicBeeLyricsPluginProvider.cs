using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MusicBeePlugin.Logging;

namespace MusicBeePlugin.Providers
{
    /// <summary>
    ///     Calls the standard MusicBee lyrics-provider ABI for an arbitrary file.
    ///     Lookups run off the HTTP worker and are de-duplicated by file path, so
    ///     client polling never starts the same provider request more than once.
    /// </summary>
    internal sealed class MusicBeeLyricsPluginProvider : ILyricsPluginProvider
    {
        private const int MaximumCachedLookups = 256;
        private static readonly Regex PluginStatePattern = new Regex(
            @"<State\b[^>]*>(?<body>.*?)</State>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly Regex PluginIdPattern = new Regex(
            @"<Id>(?<id>.*?)</Id>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly Regex PluginEnabledPattern = new Regex(
            @"<Enabled>\s*true\s*</Enabled>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly Plugin.MusicBeeApiInterface _api;
        private readonly IntPtr _apiInterfacePointer;
        private readonly string _storagePath;
        private readonly IPluginLogger _logger;
        private readonly object _retrievalGate = new object();
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _lookups =
            new ConcurrentDictionary<string, Lazy<Task<string>>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<LyricsProviderInvoker> _providers;

        public MusicBeeLyricsPluginProvider(
            Plugin.MusicBeeApiInterface api,
            IntPtr apiInterfacePointer,
            string storagePath,
            IPluginLogger logger)
        {
            _api = api;
            _apiInterfacePointer = apiInterfacePointer;
            _storagePath = storagePath ?? string.Empty;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            // Initialise provider instances while MusicBee's API pointer is known
            // to be valid. Later HTTP requests use these prepared instances only.
            _providers = DiscoverProviders()
                .OrderBy(ProviderPriority)
                .ThenBy(provider => provider.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _logger.Info("Discovered {0} callable MusicBee lyrics providers", _providers.Count);
        }

        public LyricsPluginLookup GetLyricsForTrack(string trackPath)
        {
            if (string.IsNullOrWhiteSpace(trackPath))
                return LyricsPluginLookup.NotFound;

            var normalizedPath = NormalizePath(trackPath);
            PruneCompletedLookups();
            var lazyLookup = _lookups.GetOrAdd(
                normalizedPath,
                path => new Lazy<Task<string>>(
                    () => Task.Run(() => RetrieveLyrics(path)),
                    LazyThreadSafetyMode.ExecutionAndPublication));
            var lookup = lazyLookup.Value;
            if (!lookup.IsCompleted)
                return LyricsPluginLookup.Pending;

            try
            {
                var lyrics = lookup.GetAwaiter().GetResult() ?? string.Empty;
                return lyrics.Length == 0
                    ? LyricsPluginLookup.NotFound
                    : new LyricsPluginLookup(lyrics, false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lyrics plugin lookup failed");
                return LyricsPluginLookup.NotFound;
            }
        }

        private string RetrieveLyrics(string trackPath)
        {
            try
            {
                var artist = GetTag(trackPath, Plugin.MetaDataType.Artist);
                var title = GetTag(trackPath, Plugin.MetaDataType.TrackTitle);
                var album = GetTag(trackPath, Plugin.MetaDataType.Album);

                // Most lyrics plugins keep mutable request/configuration state.
                // MusicBee calls them serially too, so preserve that contract.
                lock (_retrievalGate)
                {
                    foreach (var provider in _providers)
                    {
                        try
                        {
                            var lyrics = provider.Retrieve(trackPath, artist, title, album);
                            if (string.IsNullOrWhiteSpace(lyrics))
                                continue;

                            _logger.Info(
                                "Lyrics provider {0} returned lyrics for {1} - {2}",
                                provider.Name,
                                artist,
                                title);
                            return lyrics;
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn(
                                "Lyrics provider {0} failed: {1}",
                                provider.Name,
                                Unwrap(ex).Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to retrieve lyrics through MusicBee plugins");
            }

            return string.Empty;
        }

        private string GetTag(string trackPath, Plugin.MetaDataType type)
        {
            try
            {
                return _api.Library_GetFileTag(trackPath, type) ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private IEnumerable<LyricsProviderInvoker> DiscoverProviders()
        {
            var currentAssembly = typeof(MusicBeeLyricsPluginProvider).Assembly;
            var assemblies = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                AddAssembly(assemblies, assembly, currentAssembly);

            foreach (var path in ReadEnabledPluginPaths(_storagePath))
            {
                try
                {
                    AddAssembly(assemblies, Assembly.LoadFrom(path), currentAssembly);
                }
                catch (Exception ex)
                {
                    _logger.Debug("Could not load enabled plugin {0}: {1}", path, ex.Message);
                }
            }

            foreach (var assembly in assemblies.Values)
            {
                foreach (var provider in CreateInvokers(assembly))
                    yield return provider;
            }
        }

        private IEnumerable<LyricsProviderInvoker> CreateInvokers(Assembly assembly)
        {
            var pluginType = assembly.GetType("MusicBeePlugin.Plugin", false);
            if (pluginType == null)
                yield break;

            var initialise = pluginType.GetMethod(
                "Initialise",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { typeof(IntPtr) },
                null);
            var getProviders = pluginType.GetMethod(
                "GetProviders",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null);
            var retrieve = pluginType.GetMethod(
                "RetrieveLyrics",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[]
                {
                    typeof(string), typeof(string), typeof(string),
                    typeof(string), typeof(bool), typeof(string)
                },
                null);
            if (initialise == null || getProviders == null || retrieve == null)
                yield break;

            var assemblyName = assembly.GetName().Name;
            if (!SupportsDirectInvocation(assemblyName))
            {
                // The MusicBee lyrics ABI does not promise that a provider can be
                // initialised twice. LyricsReloaded, for example, owns a singleton
                // log file and crashes during finalization if a second instance
                // fails to start. Only create providers that we have verified are
                // safe to run alongside MusicBee's own instance.
                _logger.Debug(
                    "Skipping direct lyrics invocation for {0}; a second instance is not supported",
                    assemblyName);
                yield break;
            }

            object instance;
            object pluginInfo;
            try
            {
                instance = Activator.CreateInstance(pluginType);
                pluginInfo = initialise.Invoke(instance, new object[] { _apiInterfacePointer });
            }
            catch (Exception ex)
            {
                _logger.Debug(
                    "Could not initialise lyrics plugin {0}: {1}",
                    assembly.GetName().Name,
                    Unwrap(ex).Message);
                yield break;
            }

            if (!IsLyricsRetrievalPlugin(pluginInfo))
                yield break;

            string[] providerNames;
            try
            {
                providerNames = getProviders.Invoke(instance, Array.Empty<object>()) as string[];
            }
            catch (Exception ex)
            {
                _logger.Debug(
                    "Could not enumerate providers from {0}: {1}",
                    assembly.GetName().Name,
                    Unwrap(ex).Message);
                yield break;
            }

            foreach (var providerName in providerNames ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(providerName))
                    yield return new LyricsProviderInvoker(instance, retrieve, providerName);
            }
        }

        internal static bool SupportsDirectInvocation(string assemblyName) =>
            string.Equals(
                assemblyName,
                "mb_NeteaseLyrics",
                StringComparison.OrdinalIgnoreCase);

        private static bool IsLyricsRetrievalPlugin(object pluginInfo)
        {
            if (pluginInfo == null)
                return false;

            var typeField = pluginInfo.GetType().GetField("Type", BindingFlags.Public | BindingFlags.Instance);
            var value = typeField?.GetValue(pluginInfo);
            return string.Equals(value?.ToString(), "LyricsRetrieval", StringComparison.Ordinal);
        }

        private static void AddAssembly(
            Dictionary<string, Assembly> assemblies,
            Assembly assembly,
            Assembly currentAssembly)
        {
            if (assembly == null || assembly == currentAssembly)
                return;

            var name = assembly.FullName ?? assembly.GetName().Name;
            if (!string.IsNullOrEmpty(name))
                assemblies[name] = assembly;
        }

        internal static IReadOnlyList<string> ReadEnabledPluginPaths(string storagePath)
        {
            if (string.IsNullOrWhiteSpace(storagePath) || !Directory.Exists(storagePath))
                return Array.Empty<string>();

            try
            {
                var settingsPath = Directory.EnumerateFiles(
                        storagePath,
                        "MusicBee*Settings.ini",
                        SearchOption.TopDirectoryOnly)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (settingsPath == null)
                    return Array.Empty<string>();

                var settings = File.ReadAllText(settingsPath);
                var paths = new List<string>();
                foreach (Match state in PluginStatePattern.Matches(settings))
                {
                    var body = state.Groups["body"].Value;
                    if (!PluginEnabledPattern.IsMatch(body))
                        continue;

                    var id = PluginIdPattern.Match(body);
                    if (!id.Success)
                        continue;

                    var path = WebUtility.HtmlDecode(id.Groups["id"].Value.Trim());
                    if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                        paths.Add(path);
                }

                return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        private void PruneCompletedLookups()
        {
            if (_lookups.Count < MaximumCachedLookups)
                return;

            foreach (var pair in _lookups)
            {
                if (pair.Value.IsValueCreated && pair.Value.Value.IsCompleted)
                    _lookups.TryRemove(pair.Key, out _);
                if (_lookups.Count <= MaximumCachedLookups / 2)
                    break;
            }
        }

        private static string NormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path;
            }
        }

        private static int ProviderPriority(LyricsProviderInvoker provider)
        {
            if (Contains(provider.Name, "Netease"))
                return 0;
            if (Contains(provider.Name, "LRCLIB") ||
                Contains(provider.Name, "Musix") ||
                Contains(provider.Name, "Synchron"))
                return 1;
            return 2;
        }

        private static bool Contains(string value, string fragment) =>
            value?.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;

        private static Exception Unwrap(Exception exception) =>
            exception is TargetInvocationException target && target.InnerException != null
                ? target.InnerException
                : exception;

        private sealed class LyricsProviderInvoker
        {
            private readonly object _instance;
            private readonly MethodInfo _retrieve;

            public LyricsProviderInvoker(object instance, MethodInfo retrieve, string name)
            {
                _instance = instance;
                _retrieve = retrieve;
                Name = name;
            }

            public string Name { get; }

            public string Retrieve(string path, string artist, string title, string album)
            {
                return _retrieve.Invoke(
                    _instance,
                    new object[] { path, artist, title, album, true, Name }) as string;
            }
        }
    }
}
