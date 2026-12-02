using System.Net;
using System.Text;
using System.Text.Json;
using DProjects.Factories;
using DProjects.Utils;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DProjects.Fs.Http.Test {

    public class FilesystemHttpMiddlewarePathTests {

        // methods
        [Fact]
        public void OptionsPreserveDefaultsAndPositionalConstructorOrder() {
            // construct options through both supported constructor forms
            var defaults = new FilesystemHttpMiddleware.Options();
            var positional = new FilesystemHttpMiddleware.Options("/documents", "mem:");

            // verify defaults and the existing path-then-URL positional contract
            Assert.Equal("", defaults.FilesystemUrl);
            Assert.Equal("/", defaults.FilesystemPath);
            Assert.Equal("/documents", positional.FilesystemPath);
            Assert.Equal("mem:", positional.FilesystemUrl);
            foreach (var options in new[] { defaults, positional }) {
                Assert.Equal(FilesystemHttpMiddleware.Modes.ReadOnly, options.Mode);
                Assert.Equal("", options.AuthorizationPolicy);
                Assert.False(options.AllowAnonymous);
                Assert.True(options.AllowIfNotModifiedHeader);
                Assert.False(options.AllowDefaultDocument);
            }
        }
        [Fact]
        public async Task DefaultConfigurationMapsHttpRootToFilesystemRoot() {
            // arrange a file at the filesystem root and use the default path configuration
            var filesystem = CreateFilesystem();
            SaveText(filesystem, "/root.txt", "root");
            var options = CreateOptions();

            // request both forms of the HTTP root
            var root = await InvokeAsync(filesystem, options, "", HttpMethods.Get);
            var rootWithSlash = await InvokeAsync(filesystem, options, "/", HttpMethods.Get);
            var file = await InvokeAsync(filesystem, options, "/root.txt", HttpMethods.Get);

            // verify the default exposes the whole filesystem from the HTTP root
            Assert.Equal(HttpUtils.HTTP_OK, root.Context.Response.StatusCode);
            Assert.Equal(HttpUtils.HTTP_OK, rootWithSlash.Context.Response.StatusCode);
            Assert.Equal("root", file.Body);
            Assert.Equal("", file.Context.Response.Headers[FilesystemHttp.HEADER_FS_PATH_PREFIX].ToString());
        }
        [Theory]
        [InlineData("/files", "/files")]
        [InlineData("/files/", "/files")]
        [InlineData("/FILES", "/FILES")]
        [InlineData("/filesOther", null)]
        [InlineData("/files-other", null)]
        [InlineData("/other/files", null)]
        public async Task NativeMapHandlesMountRootsAndMatchesCompleteSegments(string requestPath, string? expectedPrefix) {
            // mount the middleware through the ASP.NET Core pipeline
            await using var app = CreateHost(CreateFilesystem(), CreateOptions(), "/files");
            await app.StartAsync(TestContext.Current.CancellationToken);
            using var client = app.GetTestClient();

            // verify the actual mount prefix or the downstream response for an unrelated path
            using var response = await client.GetAsync(requestPath, TestContext.Current.CancellationToken);
            if (expectedPrefix == null) {
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                Assert.False(response.Headers.Contains(FilesystemHttp.HEADER_FS_PATH_PREFIX));
            } else {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expectedPrefix, Assert.Single(response.Headers.GetValues(FilesystemHttp.HEADER_FS_PATH_PREFIX)));
            }
        }
        [Theory]
        [InlineData("", "/", "/", null)]
        [InlineData("", "/", "/folder?view=1", "/folder/?view=1")]
        [InlineData("", "/files", "/files?view=1", "/files/?view=1")]
        [InlineData("", "/files", "/files/?view=1", null)]
        [InlineData("/gateway", "/shares/team files", "/gateway/shares/team%20files/folder%20name?key=a%2Fb",
            "/gateway/shares/team%20files/folder%20name/?key=a%2Fb")]
        [InlineData("/gateway", "/shares/team files", "/gateway/shares/team%20files?view=1", "/gateway/shares/team%20files/?view=1")]
        [InlineData("/gateway", "/shares/team files", "/gateway/shares/team%20files/folder%20name/", null)]
        public async Task DefaultDocumentsUsePublicPathAndOriginalQuery(string upstream, string mount, string requestPath, string? location) {
            // publish a default document at each directory used by the requests
            var filesystem = CreateFilesystem("/folder", "/folder name");
            SaveText(filesystem, "/index.html", "default document");
            SaveText(filesystem, "/folder/index.html", "default document");
            SaveText(filesystem, "/folder name/index.html", "default document");
            var options = new FilesystemHttpMiddleware.Options("/", "mem:") { AllowAnonymous = true, AllowDefaultDocument = true };
            var mountPath = mount == "/" ? PathString.Empty : new PathString(mount);
            await using var app = CreateHost(filesystem, options, mountPath, new PathString(upstream));
            await app.StartAsync(TestContext.Current.CancellationToken);
            using var client = app.GetTestClient();

            // verify the complete prefix and the canonical directory URL
            using var response = await client.GetAsync(requestPath, TestContext.Current.CancellationToken);
            var expectedPrefix = upstream + mountPath.ToUriComponent();
            var prefix = response.Headers.TryGetValues(FilesystemHttp.HEADER_FS_PATH_PREFIX, out var values) ? Assert.Single(values) : "";
            Assert.Equal(expectedPrefix, prefix);
            if (location == null) {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("default document", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            } else {
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                Assert.Equal(location, response.Headers.Location?.OriginalString);
            }
        }
        [Fact]
        public async Task FilesystemPathMapsRequestsIntoConfiguredDirectory() {
            // arrange content inside and outside the configured filesystem directory
            var filesystem = CreateFilesystem("/documents");
            SaveText(filesystem, "/documents/report.txt", "inside");
            SaveText(filesystem, "/outside.txt", "outside");
            var options = CreateOptions(filesystemPath: "/documents");

            // request a path relative to the exposed filesystem directory
            var inside = await InvokeAsync(filesystem, options, "/report.txt", HttpMethods.Get);
            var outside = await InvokeAsync(filesystem, options, "/outside.txt", HttpMethods.Get);

            // verify only content rooted below FilesystemPath is visible
            Assert.Equal("inside", inside.Body);
            Assert.Equal(HttpUtils.HTTP_NOT_FOUND, outside.Context.Response.StatusCode);
        }
        [Fact]
        public async Task HttpMountAndFilesystemPathMapTogether() {
            // arrange a nested file under the configured filesystem directory
            var filesystem = CreateFilesystem("/documents", "/documents/folder");
            SaveText(filesystem, "/documents/folder/a.txt", "mapped");
            var options = CreateOptions("/documents");

            // pass the local path and HTTP mount through the request context
            var result = await InvokeAsync(filesystem, options, "/folder/a.txt", HttpMethods.Get, pathBase: "/files");

            // verify both prefixes are applied in their respective domains
            Assert.Equal(HttpUtils.HTTP_OK, result.Context.Response.StatusCode);
            Assert.Equal("mapped", result.Body);
        }
        [Theory]
        [InlineData("HEAD", 200)]
        [InlineData("OPTIONS", 204)]
        public async Task HeadAndOptionsUseMappedFilesystemPath(string method, int expectedStatusCode) {
            // arrange a file below a custom URL and filesystem mapping
            var filesystem = CreateFilesystem("/documents");
            SaveText(filesystem, "/documents/report.txt", "mapped");
            var options = CreateOptions("/documents");

            // invoke a metadata-oriented HTTP operation
            var result = await InvokeAsync(filesystem, options, "/report.txt", method, pathBase: "/files");

            // verify the mapped entry is resolved
            Assert.Equal(expectedStatusCode, result.Context.Response.StatusCode);
        }
        [Fact]
        public async Task EntryAndDirectoryResponsesReturnPathsRelativeToFilesystemPath() {
            // arrange a directory and file below the configured filesystem root
            var filesystem = CreateFilesystem("/documents", "/documents/folder");
            SaveText(filesystem, "/documents/folder/a.txt", "a");
            var options = CreateOptions("/documents");

            // request one entry and a directory listing
            var entry = await InvokeAsync(filesystem, options, "/folder/a.txt", HttpMethods.Get, accept: FilesystemHttp.MIMETYPE_FS_ENTRY, pathBase: "/files");
            var listing = await InvokeAsync(filesystem, options, "/folder", HttpMethods.Get, accept: FilesystemHttp.MIMETYPE_FS_ENTRIES, pathBase: "/files");

            // verify response paths do not disclose the configured filesystem root
            using var entryJson = JsonDocument.Parse(entry.Body);
            using var listingJson = JsonDocument.Parse(listing.Body.Trim());
            Assert.Equal("/folder/a.txt", entryJson.RootElement.GetProperty("path").GetString());
            Assert.Equal("/folder/a.txt", listingJson.RootElement.GetProperty("path").GetString());
        }
        [Fact]
        public async Task FileLifecycleStaysWithinMappedFilesystemDirectory() {
            // arrange a writable middleware mapped to a non-root filesystem directory
            var filesystem = CreateFilesystem("/documents");
            var options = CreateOptions("/documents", FilesystemHttpMiddleware.Modes.ReadWrite);

            // create, replace, read, and delete a file through the HTTP mapping
            var created = await InvokeAsync(filesystem, options, "/new.txt", HttpMethods.Put, "first", pathBase: "/files");
            var modified = await InvokeAsync(filesystem, options, "/new.txt", HttpMethods.Put, "second", pathBase: "/files");
            var read = await InvokeAsync(filesystem, options, "/new.txt", HttpMethods.Get, pathBase: "/files");
            var deleted = await InvokeAsync(filesystem, options, "/new.txt", HttpMethods.Delete, pathBase: "/files");

            // verify the lifecycle targets the mapped filesystem path only
            Assert.Equal(HttpUtils.HTTP_CREATED, created.Context.Response.StatusCode);
            Assert.Equal(HttpUtils.HTTP_OK, modified.Context.Response.StatusCode);
            Assert.Equal("second", read.Body);
            Assert.Equal(HttpUtils.HTTP_OK, deleted.Context.Response.StatusCode);
            Assert.Null(filesystem.GetEntry("/documents/new.txt"));
            Assert.Null(filesystem.GetEntry("/new.txt"));
        }
        [Theory]
        [InlineData("")]
        [InlineData("/files")]
        [InlineData("/gateway/shares/documents")]
        [InlineData("/gateway/shares/team files")]
        public async Task CopyMoveAndSyncSourcesUseMappedHttpPaths(string pathBase) {
            // arrange source entries and sync directories below the configured filesystem root
            var filesystem = CreateFilesystem("/documents", "/documents/sync-source", "/documents/sync-destination");
            SaveText(filesystem, "/documents/copy-source.txt", "copy");
            SaveText(filesystem, "/documents/move-source.txt", "move");
            SaveText(filesystem, "/documents/sync-source/synced.txt", "sync");
            var options = CreateOptions("/documents", FilesystemHttpMiddleware.Modes.ReadWrite);

            // submit operation source paths with the same escaped prefix as the HTTP client
            var prefix = new PathString(pathBase).ToUriComponent();
            var copyBody = JsonSerializer.Serialize(new FilesystemHttp.CopyRequest { Source = prefix + "/copy-source.txt" });
            var moveBody = JsonSerializer.Serialize(new FilesystemHttp.MoveRequest { Source = prefix + "/move-source.txt" });
            var syncBody = JsonSerializer.Serialize(new FilesystemHttp.SyncRequest { Source = prefix + "/sync-source", Mode = SyncModes.LeftToRight });
            var copy = await InvokeAsync(filesystem, options, "/copied.txt", HttpMethods.Put, copyBody, FilesystemHttp.MIMETYPE_FS_COPY, pathBase: pathBase);
            var move = await InvokeAsync(filesystem, options, "/moved.txt", HttpMethods.Put, moveBody, FilesystemHttp.MIMETYPE_FS_MOVE, pathBase: pathBase);
            var sync = await InvokeAsync(filesystem, options, "/sync-destination", HttpMethods.Put, syncBody, FilesystemHttp.MIMETYPE_FS_SYNC, pathBase: pathBase);

            // verify every source and destination remained under FilesystemPath
            Assert.Equal(HttpUtils.HTTP_CREATED, copy.Context.Response.StatusCode);
            Assert.Equal(HttpUtils.HTTP_CREATED, move.Context.Response.StatusCode);
            Assert.Equal(HttpUtils.HTTP_OK, sync.Context.Response.StatusCode);
            Assert.NotNull(filesystem.GetEntry("/documents/copied.txt"));
            Assert.NotNull(filesystem.GetEntry("/documents/moved.txt"));
            Assert.Null(filesystem.GetEntry("/documents/move-source.txt"));
            Assert.NotNull(filesystem.GetEntry("/documents/sync-destination/synced.txt"));
        }
        [Theory]
        [InlineData("", "/")]
        [InlineData("/files", "/files")]
        [InlineData("/gateway/shares/documents", "/gateway/shares/documents/")]
        public async Task CopySourceAtMountRootUsesExposedFilesystemRoot(string pathBase, string source) {
            // copy only the exposed directory, including its metadata
            var filesystem = CreateFilesystem("/documents");
            filesystem.SetMetadata("/documents", new Dictionary<string, string> { ["scope"] = "documents" });
            var options = CreateOptions("/documents", FilesystemHttpMiddleware.Modes.ReadWrite);
            var body = JsonSerializer.Serialize(new FilesystemHttp.CopyRequest { Source = source, Recursive = false });
            var copy = await InvokeAsync(filesystem, options, "/copied-root", HttpMethods.Put, body, FilesystemHttp.MIMETYPE_FS_COPY, pathBase: pathBase);

            // verify the source was the mapped filesystem directory
            Assert.Equal(HttpUtils.HTTP_CREATED, copy.Context.Response.StatusCode);
            Assert.Equal("documents", filesystem.GetMetadata("/documents/copied-root")["scope"]);
        }
        [Theory]
        [InlineData("/../escaped.txt")]
        [InlineData("/%2e%2e/escaped.txt")]
        [InlineData("/%252e%252e/escaped.txt")]
        [InlineData("/folder%2f..%2f..%2fescaped.txt")]
        [InlineData("/%5c..%5cescaped.txt")]
        public async Task TraversalRequestsAreRejectedBeforeFilesystemAccess(string requestPath) {
            // arrange a writable middleware with a protected filesystem root
            var filesystem = CreateFilesystem("/documents");
            var options = CreateOptions("/documents", FilesystemHttpMiddleware.Modes.ReadWrite);

            // attempt to create a file through plain and encoded traversal paths
            var result = await InvokeAsync(filesystem, options, requestPath, HttpMethods.Put, "blocked", pathBase: "/files");

            // verify the invalid path is rejected and no file escapes the configured root
            Assert.Equal(HttpUtils.HTTP_BAD_REQUEST, result.Context.Response.StatusCode);
            Assert.Null(filesystem.GetEntry("/escaped.txt"));
            Assert.Null(filesystem.GetEntry("/documents/escaped.txt"));
        }
        [Theory]
        [InlineData("/files/../secret.txt")]
        [InlineData("/files/%2e%2e/secret.txt")]
        [InlineData("/files/%252e%252e/secret.txt")]
        public async Task TraversalInOperationSourceIsRejected(string source) {
            // arrange a source outside the configured filesystem root
            var filesystem = CreateFilesystem("/documents");
            SaveText(filesystem, "/secret.txt", "secret");
            var options = CreateOptions("/documents", FilesystemHttpMiddleware.Modes.ReadWrite);
            var body = JsonSerializer.Serialize(new FilesystemHttp.CopyRequest { Source = source });

            // attempt to copy the outside source into the exposed directory
            var result = await InvokeAsync(filesystem, options, "/copied.txt", HttpMethods.Put, body, FilesystemHttp.MIMETYPE_FS_COPY, pathBase: "/files");

            // verify the source mapping cannot bypass FilesystemPath
            Assert.Equal(HttpUtils.HTTP_BAD_REQUEST, result.Context.Response.StatusCode);
            Assert.Null(filesystem.GetEntry("/documents/copied.txt"));
        }
        [Theory]
        [InlineData("/files", "")]
        [InlineData("/files", "relative.txt")]
        [InlineData("/files", "/other/secret.txt")]
        [InlineData("/files", "/files-other/secret.txt")]
        [InlineData("/files", "//files/secret.txt")]
        [InlineData("/files", "/files%2fsecret.txt")]
        [InlineData("/gateway/shares/documents", "/shares/documents/secret.txt")]
        public async Task InvalidOrOutsideOperationSourcesAreRejected(string pathBase, string sourcePath) {
            // arrange a writable mapped middleware and a copy request with an invalid HTTP source path
            var filesystem = CreateFilesystem("/documents");
            var options = CreateOptions("/documents", FilesystemHttpMiddleware.Modes.ReadWrite);
            var body = JsonSerializer.Serialize(new FilesystemHttp.CopyRequest { Source = sourcePath });

            // submit the invalid source path
            var result = await InvokeAsync(filesystem, options, "/copied.txt", HttpMethods.Put, body, FilesystemHttp.MIMETYPE_FS_COPY, pathBase: pathBase);

            // verify malformed or outside sources cannot reach the filesystem
            Assert.Equal(HttpUtils.HTTP_BAD_REQUEST, result.Context.Response.StatusCode);
            Assert.Null(filesystem.GetEntry("/documents/copied.txt"));
        }

        // methods (private)
        private static WebApplication CreateHost(IFilesystem filesystem, FilesystemHttpMiddleware.Options options, PathString mount,
            PathString upstream = default) {
            // register the factory and let the hosting pipeline handle the public prefix
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IFactoryByUrl<IFilesystem>>(new TestFilesystemFactory(filesystem));
            var app = builder.Build();
            if (upstream.HasValue) {
                app.UsePathBase(upstream);
            }
            if (mount.HasValue) {
                app.Map(mount, branch => branch.UseMiddleware<FilesystemHttpMiddleware>(options));
            } else {
                app.UseMiddleware<FilesystemHttpMiddleware>(options);
            }
            app.Run(context => {
                context.Response.StatusCode = HttpUtils.HTTP_NO_CONTENT;
                return Task.CompletedTask;
            });
            return app;
        }
        private static FilesystemHttpMiddleware.Options CreateOptions(string filesystemPath = "/",
            FilesystemHttpMiddleware.Modes mode = FilesystemHttpMiddleware.Modes.ReadOnly) {
            // create standard anonymous middleware options for path behavior tests
            return new FilesystemHttpMiddleware.Options {
                FilesystemUrl = "mem:",
                FilesystemPath = filesystemPath,
                AllowAnonymous = true,
                Mode = mode
            };
        }
        private static FilesystemMem CreateFilesystem(params string[] directories) {
            // create an in-memory filesystem with the requested directory structure
            var filesystem = new FilesystemMem(false, false);
            foreach (string directory in directories) filesystem.CreateDirectory(directory);
            return filesystem;
        }
        private static void SaveText(IFilesystem filesystem, string path, string value) {
            // store deterministic UTF-8 test content
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value));
            filesystem.SaveFile(path, stream, new SaveFileSettings());
        }
        private static async Task<(DefaultHttpContext Context, string Body)> InvokeAsync(IFilesystem filesystem, FilesystemHttpMiddleware.Options options,
            string path, string method, string body = "", string? contentType = null, string? accept = null, string pathBase = "") {
            // supply path components directly so tests can cover values HTTP servers may canonicalize
            var factory = new TestFilesystemFactory(filesystem);
            using var middleware = new FilesystemHttpMiddleware(_ => throw new InvalidOperationException("Unexpected downstream call."), factory, options);

            // create an isolated HTTP context for the request
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            var context = new DefaultHttpContext();
            context.Request.PathBase = new PathString(pathBase);
            context.Request.Path = new PathString(path);
            context.Request.Method = method;
            context.Request.ContentType = contentType;
            context.Request.ContentLength = bodyBytes.Length;
            context.Request.Body = new MemoryStream(bodyBytes);
            if (accept != null) context.Request.Headers.Accept = accept;
            context.Response.Body = new MemoryStream();

            // invoke and capture the response body
            await middleware.Invoke(context, NullLogger<IFilesystem>.Instance);
            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
            string responseBody = await reader.ReadToEndAsync();
            return (context, responseBody);
        }

        private sealed class TestFilesystemFactory : IFactoryByUrl<IFilesystem> {

            // vars
            private readonly IFilesystem mFilesystem;

            // ctor
            public TestFilesystemFactory(IFilesystem filesystem) {
                mFilesystem = filesystem;
            }

            // methods
            public IFilesystem Create(string url) {
                return mFilesystem;
            }
        }
    }
}