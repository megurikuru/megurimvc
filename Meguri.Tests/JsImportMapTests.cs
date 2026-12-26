using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meguri.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Meguri.Tests {
    public class JsImportMapTests {
        private static readonly Regex StaticImportRegex = new(
            @"(?:import|export)\s+(?:[^'""]*?\s+from\s+)?['""](?<specifier>[^'""]+)['""]",
            RegexOptions.Compiled);

        [Fact]
        public void BuildImportMap_CoversEveryRelativeModuleImportUnderWwwrootJsWithVersionHash() {
            var webRootPath = GetMeguriWebRootPath();
            using var provider = BuildServiceProvider(webRootPath);
            var env = provider.GetRequiredService<IWebHostEnvironment>();
            var fileVersionProvider = provider.GetRequiredService<IFileVersionProvider>();
            var memoryCache = provider.GetRequiredService<IMemoryCache>();

            var imports = JsImportMapHelper.BuildImportMap(
                PathString.Empty,
                env.WebRootFileProvider,
                fileVersionProvider,
                memoryCache);

            Assert.NotEmpty(imports);
            Assert.Contains("/js/meguri.js", imports.Keys);
            Assert.Contains("/js/meguri/tag-manager.js", imports.Keys);

            foreach (var (specifier, mappedUrl) in imports) {
                Assert.StartsWith("/js/", specifier, StringComparison.Ordinal);
                Assert.StartsWith(specifier + "?v=", mappedUrl, StringComparison.Ordinal);
                var version = mappedUrl[(specifier.Length + 3)..];
                Assert.False(string.IsNullOrWhiteSpace(version));
            }

            var jsRoot = Path.Combine(webRootPath, "js");
            var jsFiles = Directory.GetFiles(jsRoot, "*.js", SearchOption.AllDirectories);
            Assert.NotEmpty(jsFiles);

            var foundRelativeImports = 0;
            foreach (var jsFile in jsFiles) {
                var relativeFromWebRoot = "/" + Path.GetRelativePath(webRootPath, jsFile).Replace('\\', '/');
                var importerUri = new Uri("https://meguri.fans" + relativeFromWebRoot);
                var source = File.ReadAllText(jsFile);

                foreach (Match match in StaticImportRegex.Matches(source)) {
                    var rawSpecifier = match.Groups["specifier"].Value;
                    if (!rawSpecifier.StartsWith("./", StringComparison.Ordinal)
                        && !rawSpecifier.StartsWith("../", StringComparison.Ordinal)
                        && !rawSpecifier.StartsWith("/", StringComparison.Ordinal)) {
                        continue;
                    }

                    foundRelativeImports++;
                    var resolvedModulePath = new Uri(importerUri, rawSpecifier).AbsolutePath;
                    Assert.True(
                        imports.ContainsKey(resolvedModulePath),
                        $"Import '{rawSpecifier}' in '{relativeFromWebRoot}' resolved to '{resolvedModulePath}', which is missing from importmap.");
                }
            }

            Assert.True(foundRelativeImports >= 9);
        }

        [Fact]
        public void BuildImportMap_AppliesRequestPathBase_AndUpdatesHashWhenSubmoduleChanges() {
            var tempRoot = Path.Combine(Path.GetTempPath(), "meguri-importmap-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "js", "meguri"));

            try {
                var entryPath = Path.Combine(tempRoot, "js", "meguri.js");
                var subModulePath = Path.Combine(tempRoot, "js", "meguri", "tag-manager.js");
                File.WriteAllText(entryPath, "import { TagManager } from './meguri/tag-manager.js';");
                File.WriteAllText(subModulePath, "export class TagManager { static v = 1; }");

                IReadOnlyDictionary<string, string> firstMap;
                using (var provider1 = BuildServiceProvider(tempRoot)) {
                    firstMap = JsImportMapHelper.BuildImportMap(
                        new PathString("/subapp"),
                        provider1.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider,
                        provider1.GetRequiredService<IFileVersionProvider>());
                }

                Assert.True(firstMap.TryGetValue("/subapp/js/meguri/tag-manager.js", out var initialSubUrl));
                Assert.StartsWith("/subapp/js/meguri/tag-manager.js?v=", initialSubUrl, StringComparison.Ordinal);
                var initialEntryUrl = firstMap["/subapp/js/meguri.js"];

                // Update only the submodule while keeping meguri.js unchanged
                File.WriteAllText(subModulePath, "export class TagManager { static v = 2; }");

                IReadOnlyDictionary<string, string> secondMap;
                using (var provider2 = BuildServiceProvider(tempRoot)) {
                    secondMap = JsImportMapHelper.BuildImportMap(
                        new PathString("/subapp"),
                        provider2.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider,
                        provider2.GetRequiredService<IFileVersionProvider>());
                }

                Assert.Equal(initialEntryUrl, secondMap["/subapp/js/meguri.js"]);
                Assert.NotEqual(initialSubUrl, secondMap["/subapp/js/meguri/tag-manager.js"]);
            } finally {
                if (Directory.Exists(tempRoot)) {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [Fact]
        public async Task HeadPartialView_RendersImportMapScriptWithoutTagHelperSuppression() {
            var webRootPath = GetMeguriWebRootPath();
            using var provider = BuildServiceProvider(webRootPath);
            using var scope = provider.CreateScope();

            var viewEngine = scope.ServiceProvider.GetRequiredService<IRazorViewEngine>();
            var tempDataProvider = scope.ServiceProvider.GetRequiredService<ITempDataProvider>();

            var viewResult = viewEngine.GetView(executingFilePath: null, viewPath: "~/Views/Shared/_Head.cshtml", isMainPage: false);
            Assert.True(viewResult.Success, $"Could not locate ~/Views/Shared/_Head.cshtml. Searched: {string.Join(", ", viewResult.SearchedLocations)}");

            var httpContext = new DefaultHttpContext {
                RequestServices = scope.ServiceProvider
            };
            var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
            var viewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary()) {
                ["Title"] = "Post Details"
            };
            var tempData = new TempDataDictionary(httpContext, tempDataProvider);

            await using var writer = new StringWriter();
            var viewContext = new ViewContext(
                actionContext,
                viewResult.View,
                viewData,
                tempData,
                writer,
                new HtmlHelperOptions());

            await viewResult.View.RenderAsync(viewContext);
            var html = writer.ToString();

            var scriptMatch = Regex.Match(
                html,
                @"<script type=""importmap"">(?<json>\{.*?\})</script>",
                RegexOptions.Singleline);
            Assert.True(scriptMatch.Success, $"Expected <script type=\"importmap\"> in rendered _Head.cshtml, but got:\n{html}");

            using var doc = JsonDocument.Parse(scriptMatch.Groups["json"].Value);
            Assert.True(doc.RootElement.TryGetProperty("imports", out var importsElement));
            Assert.True(importsElement.TryGetProperty("/js/meguri/tag-manager.js", out var tagManagerUrl));
            Assert.StartsWith("/js/meguri/tag-manager.js?v=", tagManagerUrl.GetString(), StringComparison.Ordinal);
        }

        private static ServiceProvider BuildServiceProvider(string webRootPath) {
            var contentRootPath = Path.GetDirectoryName(webRootPath)!;
            var services = new ServiceCollection();
            var env = new StubWebHostEnvironment {
                ApplicationName = typeof(Meguri.Controllers.HomeController).Assembly.GetName().Name!,
                ContentRootPath = contentRootPath,
                ContentRootFileProvider = new PhysicalFileProvider(contentRootPath),
                WebRootPath = webRootPath,
                WebRootFileProvider = new PhysicalFileProvider(webRootPath),
                EnvironmentName = Environments.Production
            };

            var diagnosticListener = new DiagnosticListener("Meguri.Tests");
            services.AddSingleton<DiagnosticSource>(diagnosticListener);
            services.AddSingleton(diagnosticListener);
            services.AddSingleton<IWebHostEnvironment>(env);
            services.AddSingleton<IHostEnvironment>(env);
            services.AddLogging();
            services.AddMemoryCache();
            services.AddSingleton(HtmlEncoder.Default);
            services.AddLocalization(options => options.ResourcesPath = "Resources");
            services.AddControllersWithViews()
                .AddApplicationPart(typeof(Meguri.Controllers.HomeController).Assembly)
                .AddViewLocalization();

            return services.BuildServiceProvider();
        }

        private static string GetMeguriWebRootPath() {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null) {
                var candidate = Path.Combine(dir.FullName, "Meguri", "wwwroot");
                if (Directory.Exists(candidate)) {
                    return candidate;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate Meguri/wwwroot from test base directory.");
        }

        private sealed class StubWebHostEnvironment : IWebHostEnvironment {
            public string WebRootPath { get; set; } = string.Empty;
            public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
            public string ApplicationName { get; set; } = string.Empty;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
            public string ContentRootPath { get; set; } = string.Empty;
            public string EnvironmentName { get; set; } = Environments.Production;
        }
    }
}
