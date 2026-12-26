#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace Meguri.Helpers {
    /// <summary>
    /// wwwroot/js 配下の ES Module にコンテンツハッシュ付き URL (?v=...) を割り当てる
    /// &lt;script type="importmap"&gt; を生成するヘルパー。
    /// </summary>
    public static class JsImportMapHelper {
        public static IReadOnlyDictionary<string, string> BuildImportMap(
            PathString requestPathBase,
            IFileProvider? webRootFileProvider,
            IFileVersionProvider fileVersionProvider,
            IMemoryCache? memoryCache = null) {
            ArgumentNullException.ThrowIfNull(fileVersionProvider);

            if (webRootFileProvider == null) {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var subpaths = GetJsModuleSubpaths(webRootFileProvider, memoryCache);
            var imports = new Dictionary<string, string>(subpaths.Count, StringComparer.Ordinal);

            foreach (var subpath in subpaths) {
                var clientPath = requestPathBase.Add(new PathString(subpath)).Value ?? subpath;
                var versionedPath = fileVersionProvider.AddFileVersionToPath(requestPathBase, clientPath);
                imports[clientPath] = versionedPath;
            }

            return imports;
        }

        public static IHtmlContent RenderImportMap(
            HttpContext? httpContext,
            IWebHostEnvironment? webHostEnvironment,
            IFileVersionProvider? fileVersionProvider) {
            if (webHostEnvironment?.WebRootFileProvider == null || fileVersionProvider == null) {
                return HtmlString.Empty;
            }

            var pathBase = httpContext?.Request.PathBase ?? PathString.Empty;
            var memoryCache = httpContext?.RequestServices?.GetService<IMemoryCache>();
            var imports = BuildImportMap(pathBase, webHostEnvironment.WebRootFileProvider, fileVersionProvider, memoryCache);
            if (imports.Count == 0) {
                return HtmlString.Empty;
            }

            var payload = JsonSerializer.Serialize(new { imports });
            // Razor 上の生の <script type="importmap"> は ASP.NET Core の ImportMapTagHelper に
            // 抑制されるため、IHtmlContent として直接出力する。
            return new HtmlString($"<script type=\"importmap\">{payload}</script>");
        }

        private static IReadOnlyList<string> GetJsModuleSubpaths(IFileProvider fileProvider, IMemoryCache? memoryCache) {
            if (memoryCache == null) {
                return EnumerateJsSubpaths(fileProvider);
            }

            var cacheKey = (typeof(JsImportMapHelper), fileProvider);
            return memoryCache.GetOrCreate(cacheKey, entry => {
                entry.AddExpirationToken(fileProvider.Watch("js/**/*.js"));
                return EnumerateJsSubpaths(fileProvider);
            }) ?? Array.Empty<string>();
        }

        private static IReadOnlyList<string> EnumerateJsSubpaths(IFileProvider fileProvider) {
            var results = new List<string>();
            CollectJsFiles(fileProvider, "js", results);
            results.Sort(StringComparer.Ordinal);
            return results;
        }

        private static void CollectJsFiles(IFileProvider fileProvider, string directoryPath, List<string> results) {
            var contents = fileProvider.GetDirectoryContents(directoryPath);
            if (!contents.Exists) {
                return;
            }

            foreach (var item in contents) {
                if (string.IsNullOrEmpty(item.Name) || item.Name.StartsWith('.')) {
                    continue;
                }

                var childPath = $"{directoryPath}/{item.Name}";
                if (item.IsDirectory) {
                    CollectJsFiles(fileProvider, childPath, results);
                } else if (item.Name.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) {
                    results.Add("/" + childPath);
                }
            }
        }
    }
}
