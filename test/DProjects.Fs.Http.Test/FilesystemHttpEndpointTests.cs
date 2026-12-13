using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DProjects.Factories;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Modes = DProjects.Fs.Http.FilesystemHttpEndpoint.Modes;

namespace DProjects.Fs.Http.Test {

    public class FilesystemHttpEndpointTests {

        // consts
        private const string POLICY = "FilesystemAccess";
        private const string MOUNT = "/gateway/shares/team%20files";

        // props
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        // methods
        [Fact]
        public void ValidatesOptionsBeforeActivatingTheProvider() {
            var factory = new TestFilesystemFactory();
            var defaults = new FilesystemHttpEndpoint.Options();
            var positional = new FilesystemHttpEndpoint.Options("/public", "mem:");
            Assert.Equal("/", defaults.FilesystemPath);
            Assert.Equal("", defaults.FilesystemUrl);
            Assert.Equal("/public", positional.FilesystemPath);
            Assert.Equal("mem:", positional.FilesystemUrl);
            Assert.All(new[] { defaults, positional }, options => {
                Assert.Equal(Modes.ReadOnly, options.Mode);
                Assert.True(options.AllowIfNotModifiedHeader);
                Assert.False(options.AllowDefaultDocument);
            });
            Assert.Throws<ArgumentException>(() => new FilesystemHttpEndpoint(factory, new("/../public", "mem:")));
            Assert.Throws<ArgumentOutOfRangeException>(() => new FilesystemHttpEndpoint(factory, new() { Mode = (Modes)int.MaxValue }));
            Assert.Empty(factory.Created);
        }
        [Fact]
        public async Task MappingWithoutHostAuthorizationPermitsAnonymousAccess() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(), app => app.MapGroup("/files"));
            await app.StartAsync(Token);

            // inspect all six endpoints with a host that has no authorization configuration
            var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).ToArray();
            Assert.Equal(6, endpoints.Length);
            Assert.All(endpoints, endpoint => {
                Assert.Null(endpoint.Metadata.GetMetadata<IAuthorizeData>());
                Assert.Null(endpoint.Metadata.GetMetadata<AuthorizationPolicy>());
                Assert.Null(endpoint.Metadata.GetMetadata<IAuthorizationRequirementData>());
                Assert.Null(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
            });
            using var client = app.GetTestClient();
            using var response = await SendAsync(client, HttpMethod.Put, "/files/entry.txt", new StringContent("public"));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
        [Fact]
        public async Task MapsRootAndPreservesMoreSpecificApplicationRoutes() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(), app => {
                app.MapGet("/health", () => "healthy");
                return app;
            });
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var root = await SendAsync(client, HttpMethod.Get, "/", accept: FilesystemHttp.MIMETYPE_FS_ENTRY);
            Assert.Equal(HttpStatusCode.OK, root.StatusCode);
            Assert.Equal("", Prefix(root));
            Assert.Equal("/", (await ReadEntryAsync(root)).Path);
            using var health = await client.GetAsync("/health", Token);
            Assert.Equal("healthy", await health.Content.ReadAsStringAsync(Token));
            Assert.False(health.Headers.Contains(FilesystemHttp.HEADER_FS_PATH_PREFIX));
            using var post = await SendAsync(client, HttpMethod.Post, "/");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        }
        [Fact]
        public async Task AGroupMountTakesPrecedenceOverAnIndependentRootFilesystem() {
            var root = new ProbeFilesystem();
            root.CreateDirectory("/files");
            SaveText(root, "/files/report.txt", "root provider");
            var mounted = new ProbeFilesystem();
            mounted.CreateDirectory("/public");
            SaveText(mounted, "/public/report.txt", "mounted provider");
            var factory = new TestFilesystemFactory(url => url == "mem:mounted" ? mounted : root);
            await using var app = CreateHost(factory, WritableOptions(), app => {
                app.Services.GetRequiredKeyedService<FilesystemHttpEndpoint>("mounted").Map(app.MapGroup("/files"));
                app.MapPost("/files/refresh", () => Results.NoContent());
                return app;
            }, services => services.AddKeyedSingleton("mounted", (_, _) =>
                new FilesystemHttpEndpoint(factory, new("/public", "mem:mounted"))));
            await app.StartAsync(Token);
            using var client = app.GetTestClient();

            // the group owns its matching paths while the root still serves unrelated paths
            using var groupEntry = await SendAsync(client, HttpMethod.Get, "/FILES/report.txt", accept: FilesystemHttp.MIMETYPE_FS_ENTRY);
            Assert.Equal("/FILES", Prefix(groupEntry));
            Assert.Equal("/report.txt", (await ReadEntryAsync(groupEntry)).Path);
            Assert.Equal("mounted provider", await client.GetStringAsync("/files/report.txt", Token));
            using var rootEntry = await SendAsync(client, HttpMethod.Get, "/", accept: FilesystemHttp.MIMETYPE_FS_ENTRY);
            Assert.Equal("", Prefix(rootEntry));
            Assert.Equal("/", (await ReadEntryAsync(rootEntry)).Path);
            using var blockedWrite = await SendAsync(client, HttpMethod.Put, "/files/report.txt", new StringContent("blocked"));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, blockedWrite.StatusCode);
            Assert.Equal("root provider".Length, root.GetEntry("/files/report.txt")?.Length);

            // unsupported methods use native routing and explicit app endpoints can handle them
            using var unsupported = await SendAsync(client, HttpMethod.Post, "/files/report.txt");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, unsupported.StatusCode);
            Assert.False(unsupported.Headers.Contains(FilesystemHttp.HEADER_FS_PATH_PREFIX));
            using var refresh = await SendAsync(client, HttpMethod.Post, "/files/refresh");
            Assert.Equal(HttpStatusCode.NoContent, refresh.StatusCode);
        }
        [Fact]
        public async Task ResolvesNestedMountsAndUsesProviderRelativeEntryPaths() {
            var filesystem = new ProbeFilesystem();
            filesystem.CreateDirectory("/public");
            filesystem.CreateDirectory("/public/nested");
            SaveText(filesystem, "/outside.txt", "secret");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions("/public"), MapNested);
            await app.StartAsync(Token);
            using var client = app.GetTestClient();

            // verify both forms of the group root and a literal percent escape in a nested filename
            foreach (string path in new[] { MOUNT, MOUNT + "/" }) {
                using var root = await SendAsync(client, HttpMethod.Get, path, accept: FilesystemHttp.MIMETYPE_FS_ENTRY);
                Assert.Equal(MOUNT, Prefix(root));
                Assert.Equal("/", (await ReadEntryAsync(root)).Path);
            }
            const string subpath = "/nested/literal%2520name.txt";
            using var upload = new ByteArrayContent(Encoding.UTF8.GetBytes("initial"));
            using var created = await SendAsync(client, HttpMethod.Put, MOUNT + subpath, upload);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal(FilesystemHttp.MIMETYPE_FS_ENTRY, created.Content.Headers.ContentType?.MediaType);
            Assert.Equal("/nested/literal%20name.txt", (await ReadEntryAsync(created)).Path);
            using var append = new StringContent(" not JSON", Encoding.UTF8, FilesystemHttp.MIMETYPE_FS_APPEND);
            using var appended = await SendAsync(client, HttpMethod.Put, MOUNT + subpath, append);
            Assert.Equal(HttpStatusCode.OK, appended.StatusCode);
            Assert.Equal("initial not JSON", await client.GetStringAsync(MOUNT + subpath, Token));
            using var listing = await SendAsync(client, HttpMethod.Get, MOUNT + "/nested?mode=Files&pattern=*.txt", accept: FilesystemHttp.MIMETYPE_FS_ENTRIES);
            Assert.Equal(FilesystemHttp.MIMETYPE_FS_ENTRIES, listing.Content.Headers.ContentType?.MediaType);
            var lines = (await listing.Content.ReadAsStringAsync(Token)).Split('\n');
            Assert.Equal("", lines[1]);
            Assert.Equal("/nested/literal%20name.txt", EntryDTO.FromJson(lines[0]).Path);
            using var outside = await client.GetAsync(MOUNT + "/outside.txt", Token);
            Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
            Assert.NotNull(filesystem.GetEntry("/public/nested/literal%20name.txt"));
        }
        [Theory]
        [InlineData(false, "/SHARES/CAF%C3%89%21")]
        [InlineData(false, "/shares/caf%c3%a9!")]
        [InlineData(true, "/SHARES/CAF%C3%89%21")]
        [InlineData(true, "/shares/caf%c3%a9!")]
        public async Task UnicodeMountsKeepThePublicPrefixWhenTheProxyStripsPathBase(bool proxyStripsPathBase, string rawGroup) {
            const string pathBase = "/préfixe";
            const string escapedBase = "/pr%C3%A9fixe";
            const string folder = "/雪%20 folder";
            const string escapedFolder = "/%E9%9B%AA%2520%20folder";
            const string query = "?next=one%2Ftwo&next=three";
            var filesystem = new ProbeFilesystem();
            filesystem.CreateDirectory("/public" + folder);
            SaveText(filesystem, "/public" + folder + "/index.html", "default page");
            var options = new FilesystemHttpEndpoint.Options("/public", "mem:") {
                AllowDefaultDocument = true, Mode = Modes.ReadWrite
            };
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), options, app => {
                if (!proxyStripsPathBase) {
                    app.UsePathBase(pathBase);
                }
                app.UseRouting();
                return app.MapGroup("/shares").MapGroup("/Café!");
            });
            await app.StartAsync(Token);

            // control the raw target separately from the decoded path that is matched by routing
            var server = app.GetTestServer();
            string publicPrefix = escapedBase + rawGroup;
            string targetPrefix = proxyStripsPathBase ? rawGroup : publicPrefix;
            foreach (string suffix in new[] { "", "/", escapedFolder, escapedFolder + "/" }) {
                string rawPath = targetPrefix + suffix;
                var response = await server.SendAsync(context => {
                    context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = rawPath + query;
                    context.Request.Path = PathString.FromUriComponent(rawPath);
                    context.Request.PathBase = proxyStripsPathBase ? pathBase : "";
                    context.Request.QueryString = new QueryString(query);
                    if (suffix == "" || suffix == "/") {
                        context.Request.Headers.Accept = FilesystemHttp.MIMETYPE_FS_ENTRY;
                    }
                }, Token);
                Assert.Equal(publicPrefix, response.Response.Headers[FilesystemHttp.HEADER_FS_PATH_PREFIX].ToString());
                using var reader = new StreamReader(response.Response.Body);
                if (suffix == escapedFolder) {
                    Assert.Equal(StatusCodes.Status302Found, response.Response.StatusCode);
                    Assert.Equal(publicPrefix + escapedFolder + "/" + query, response.Response.Headers.Location.ToString());
                } else {
                    Assert.Equal(StatusCodes.Status200OK, response.Response.StatusCode);
                    string body = await reader.ReadToEndAsync(Token);
                    if (suffix == escapedFolder + "/") {
                        Assert.Equal("default page", body);
                    } else {
                        using var entry = JsonDocument.Parse(body);
                        Assert.Equal("/", entry.RootElement.GetProperty("path").GetString());
                        Assert.Equal("directory", entry.RootElement.GetProperty("type").GetString());
                    }
                }
            }

            // resolve a public source path with different casing and escaping behind either kind of proxy
            byte[] copy = JsonSerializer.SerializeToUtf8Bytes(new FilesystemHttp.CopyRequest {
                Source = escapedBase + "/shares/caf%C3%A9!" + folder + "/index.html"
            });
            using var requestBody = new MemoryStream(copy);
            var transfer = await server.SendAsync(context => {
                string target = targetPrefix + "/copied.html";
                context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = target;
                context.Request.Path = PathString.FromUriComponent(target);
                context.Request.PathBase = proxyStripsPathBase ? pathBase : "";
                context.Request.Method = HttpMethods.Put;
                context.Request.ContentType = FilesystemHttp.MIMETYPE_FS_COPY;
                context.Request.ContentLength = copy.Length;
                context.Request.Body = requestBody;
            }, Token);
            Assert.Equal(StatusCodes.Status201Created, transfer.Response.StatusCode);
            Assert.Equal(publicPrefix, transfer.Response.Headers[FilesystemHttp.HEADER_FS_PATH_PREFIX].ToString());
            using var transferBody = new StreamReader(transfer.Response.Body);
            Assert.Empty(await transferBody.ReadToEndAsync(Token));
            using var copied = new StreamReader(filesystem.LoadReadStream("/public/copied.html", new()));
            Assert.Equal("default page", await copied.ReadToEndAsync(Token));
        }
        [Fact]
        public async Task StrippedPathBaseDoesNotTakeItsSpellingFromAFileInARepeatedRouteGroup() {
            const string rawGroup = "/caf%C3%A9%21";
            const string rawTarget = rawGroup + "/caf%C3%A9!";
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/café!", "file");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions(), app => app.MapGroup("/Café!"));
            await app.StartAsync(Token);

            // the stripped prefix, group, and filename decode to the same segment
            var response = await app.GetTestServer().SendAsync(context => {
                context.Request.PathBase = "/Café!";
                context.Request.Path = PathString.FromUriComponent(rawTarget);
                context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = rawTarget;
                context.Request.Headers.Accept = FilesystemHttp.MIMETYPE_FS_ENTRY;
            }, Token);
            Assert.Equal(StatusCodes.Status200OK, response.Response.StatusCode);
            using var reader = new StreamReader(response.Response.Body);
            Assert.Equal("/café!", EntryDTO.FromJson(await reader.ReadToEndAsync(Token)).Path);
            Assert.Equal("/Caf%C3%A9!" + rawGroup, response.Response.Headers[FilesystemHttp.HEADER_FS_PATH_PREFIX].ToString());
        }
        [Fact]
        public async Task PreservesMetadataCapabilityAndMethodDiscovery() {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/entry.txt", "text");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions(), app => app.MapGroup("/fs"));
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            const string path = "/fs/entry.txt";
            var date = new DateTime(2024, 2, 5, 6, 7, 8, DateTimeKind.Utc);

            // metadata wins over a simultaneous modification date, and an explicit null date is a no-op
            using var patch = await SendAsync(client, HttpMethod.Patch, path, JsonBody(new FilesystemHttp.PatchRequest {
                Metadata = new Dictionary<string, string> { ["scope"] = "test" }, Modified = date
            }, FilesystemHttp.MIMETYPE_FS_ENTRY));
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
            Assert.NotEqual(date, filesystem.GetEntry("/entry.txt")?.Modified);
            using var touch = await SendAsync(client, HttpMethod.Patch, path, JsonBody(new FilesystemHttp.PatchRequest {
                Modified = date
            }, FilesystemHttp.MIMETYPE_FS_ENTRY));
            Assert.Equal(HttpStatusCode.OK, touch.StatusCode);
            using var noChange = await SendAsync(client, HttpMethod.Patch, path, new StringContent("""{"modified":null}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, noChange.StatusCode);
            Assert.Equal(date, filesystem.GetEntry("/entry.txt")?.Modified.ToUniversalTime());
            using var metadata = await SendAsync(client, HttpMethod.Get, path, accept: FilesystemHttp.MIMETYPE_FS_METADATA);
            Assert.Equal(FilesystemHttp.MIMETYPE_FS_METADATA, metadata.Content.Headers.ContentType?.MediaType);
            Assert.Equal("test", JsonSerializer.Deserialize<Dictionary<string, string>>(await metadata.Content.ReadAsStringAsync(Token))?["scope"]);
            using var capability = await SendAsync(client, HttpMethod.Get, path + "?feature=Metadata", accept: FilesystemHttp.MIMETYPE_FS_SUPPORTS);
            Assert.Null(capability.Content.Headers.ContentType);
            Assert.True(JsonSerializer.Deserialize<bool>(await capability.Content.ReadAsStringAsync(Token)));
            using var invalidFeature = await SendAsync(client, HttpMethod.Get, path + "?feature=invalid", accept: FilesystemHttp.MIMETYPE_FS_SUPPORTS);
            Assert.Equal(HttpStatusCode.BadRequest, invalidFeature.StatusCode);

            // HEAD and OPTIONS report metadata for an existing entry and 404 for a missing entry
            using var head = await SendAsync(client, HttpMethod.Head, path);
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal("text/plain", head.Content.Headers.ContentType?.MediaType);
            Assert.Equal(4, head.Content.Headers.ContentLength);
            Assert.Empty(await head.Content.ReadAsStringAsync(Token));
            using var options = await SendAsync(client, HttpMethod.Options, path);
            Assert.Equal(HttpStatusCode.NoContent, options.StatusCode);
            Assert.Equal(new[] { "OPTIONS", "GET", "HEAD", "PUT", "DELETE", "PATCH" }, options.Content.Headers.Allow);
            foreach (var method in new[] { HttpMethod.Head, HttpMethod.Options }) {
                using var missing = await SendAsync(client, method, "/fs/missing");
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }
        }
        [Theory]
        [InlineData("bytes=0-0", "a", "bytes 0-0/5")]
        [InlineData("bytes=2-", "cde", "bytes 2-4/5")]
        [InlineData("bytes=3-20", "de", "bytes 3-4/5")]
        [InlineData("BYTES=-2", "de", "bytes 3-4/5")]
        [InlineData("bytes=5-", "", "bytes */5")]
        [InlineData("bytes=-0", "", "bytes */5")]
        [InlineData("bytes=invalid", "abcde", null)]
        [InlineData("bytes=0-0,2-2", "abcde", null)]
        public async Task HandlesByteRanges(string range, string expected, string? contentRange) {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/data.txt", "abcde");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions());
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/data.txt");
            request.Headers.TryAddWithoutValidation("Range", range);
            using var response = await client.SendAsync(request, Token);
            var status = contentRange == null ? HttpStatusCode.OK :
                expected.Length == 0 ? HttpStatusCode.RequestedRangeNotSatisfiable : HttpStatusCode.PartialContent;
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync(Token));
            Assert.Equal(contentRange, response.Content.Headers.ContentRange?.ToString());
            if (status == HttpStatusCode.PartialContent) {
                var interval = response.Content.Headers.ContentRange!;
                Assert.Equal(interval.From, filesystem.ReadSettings?.Offset);
                Assert.Equal(interval.To - interval.From + 1, filesystem.ReadSettings?.Length);
            } else if (status == HttpStatusCode.RequestedRangeNotSatisfiable) {
                Assert.Null(filesystem.ReadSettings);
            }
        }
        [Fact]
        public async Task AppliesConditionalRequestsUsingUtcSecondPrecision() {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/entry.txt", "text");
            var modified = new DateTime(2024, 2, 5, 6, 7, 8, 765, DateTimeKind.Utc);
            filesystem.Touch("/entry.txt", modified.ToLocalTime());
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions());
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            foreach (int seconds in new[] { -1, 0, 1 }) {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/entry.txt");
                request.Headers.IfModifiedSince = modified.AddSeconds(seconds);
                using var response = await client.SendAsync(request, Token);
                Assert.Equal(seconds < 0 ? HttpStatusCode.OK : HttpStatusCode.NotModified, response.StatusCode);
                Assert.Equal(modified.AddMilliseconds(-765), response.Content.Headers.LastModified);
                Assert.True(response.Headers.CacheControl?.NoCache);
            }
        }
        [Fact]
        public async Task DefaultDocumentsRedirectWithThePublicPathAndLeaveProtocolReadsOnTheDirectory() {
            var filesystem = new ProbeFilesystem();
            filesystem.CreateDirectory("/literal%20folder");
            filesystem.CreateDirectory("/empty");
            SaveText(filesystem, "/index.html", "root");
            SaveText(filesystem, "/literal%20folder/index.html", "nested");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem),
                new("/", "mem:") { AllowDefaultDocument = true }, MapNested);
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            foreach (var (path, body) in new[] { (MOUNT, "root"), (MOUNT + "/literal%2520folder", "nested") }) {
                using var redirect = await client.GetAsync(path + "?key=a%2Fb", Token);
                Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
                Assert.Equal(path + "/?key=a%2Fb", redirect.Headers.Location?.OriginalString);
                Assert.Equal(body, await client.GetStringAsync(path + "/", Token));
                using var entry = await SendAsync(client, HttpMethod.Get, path, accept: FilesystemHttp.MIMETYPE_FS_ENTRY);
                Assert.Equal(EntryType.Directory, (await ReadEntryAsync(entry)).Type);
            }
            using var empty = await client.GetAsync(MOUNT + "/empty", Token);
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.Empty(await empty.Content.ReadAsStringAsync(Token));
        }
        [Fact]
        public async Task RedirectsTheSlashlessUpstreamRootWhenThereIsNoRouteGroup() {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/index.html", "root");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem),
                new("/", "mem:") { AllowDefaultDocument = true }, app => {
                    app.UsePathBase("/gateway");
                    app.UseRouting();
                    return app;
                });
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var redirect = await client.GetAsync("/gateway?x=1", Token);
            Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
            Assert.Equal("/gateway/?x=1", redirect.Headers.Location?.OriginalString);
            Assert.Equal("/gateway", Prefix(redirect));
            Assert.Equal("root", await client.GetStringAsync("/gateway/", Token));
        }
        [Theory]
        [InlineData(Modes.ReadOnly, false, "OPTIONS,GET,HEAD")]
        [InlineData(Modes.ReadWrite, true, "OPTIONS,GET,HEAD")]
        [InlineData(Modes.WriteOnly, false, "OPTIONS,PUT,DELETE,PATCH")]
        public async Task EnforcesTheEndpointModeAndProviderReadOnlyFlag(Modes mode, bool providerReadonly, string allow) {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/entry.txt", "original");
            filesystem.IsReadonly = providerReadonly;
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), new("/", "mem:") { Mode = mode });
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var options = await SendAsync(client, HttpMethod.Options, "/entry.txt");
            Assert.Equal(allow.Split(','), options.Content.Headers.Allow);
            foreach (var method in mode == Modes.WriteOnly ? new[] { HttpMethod.Get, HttpMethod.Head } : new[] { HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch }) {
                int callsBefore = filesystem.EntryCalls;
                using var response = await SendAsync(client, method, "/entry.txt");
                Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
                Assert.Equal(callsBefore, filesystem.EntryCalls);
            }
            if (mode == Modes.WriteOnly) {
                using var upload = await SendAsync(client, HttpMethod.Put, "/entry.txt", new StringContent("replacement"));
                Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
            }
        }
        [Fact]
        public async Task WriteOnlyStillReturnsEntryInformationFromPermittedOperations() {
            var filesystem = new ProbeFilesystem();
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem),
                new("/", "mem:") { Mode = Modes.WriteOnly });
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            const string path = "/entry.txt";

            // OPTIONS discloses existence and PUT distinguishes creation from replacement
            using var missing = await SendAsync(client, HttpMethod.Options, path);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var created = await SendAsync(client, HttpMethod.Put, path, new ByteArrayContent([1]));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var replaced = await SendAsync(client, HttpMethod.Put, path, new ByteArrayContent([2, 3]));
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            Assert.Equal(FilesystemHttp.MIMETYPE_FS_ENTRY, replaced.Content.Headers.ContentType?.MediaType);
            using var entry = JsonDocument.Parse(await replaced.Content.ReadAsStringAsync(Token));
            Assert.Equal(path, entry.RootElement.GetProperty("path").GetString());
            Assert.Equal("file", entry.RootElement.GetProperty("type").GetString());
            Assert.Equal(2, entry.RootElement.GetProperty("length").GetInt64());
            using var existing = await SendAsync(client, HttpMethod.Options, path);
            Assert.Equal(HttpStatusCode.NoContent, existing.StatusCode);
        }
        [Theory]
        [InlineData("PATCH", FilesystemHttp.MIMETYPE_FS_ENTRY, HttpStatusCode.BadRequest)]
        [InlineData("PATCH", "text/plain", HttpStatusCode.UnsupportedMediaType)]
        [InlineData("PUT", FilesystemHttp.MIMETYPE_FS_COPY, HttpStatusCode.BadRequest)]
        public async Task RejectsInvalidJsonOrUnsupportedMediaTypesBeforeMutation(string method, string mediaType, HttpStatusCode status) {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/entry.txt", "original");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions());
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var invalid = await SendAsync(client, new HttpMethod(method), "/entry.txt", new StringContent("{private", Encoding.UTF8, mediaType));
            Assert.Equal(status, invalid.StatusCode);
            Assert.DoesNotContain("private", await invalid.Content.ReadAsStringAsync(Token));
            Assert.Equal("original", await client.GetStringAsync("/entry.txt", Token));
        }
        [Theory]
        [InlineData(FilesystemHttp.MIMETYPE_FS_COPY)]
        [InlineData(FilesystemHttp.MIMETYPE_FS_MOVE)]
        [InlineData(FilesystemHttp.MIMETYPE_FS_SYNC)]
        public async Task TransferSourcesStayInsideThePublicMount(string mediaType) {
            var filesystem = new ProbeFilesystem();
            filesystem.CreateDirectory("/public");
            SaveText(filesystem, "/secret.txt", "outside");
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions("/public"), MapNested);
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            foreach (string source in new[] { "", "/secret.txt", MOUNT + "-other/secret.txt", MOUNT + "/%252e%252e/secret.txt", MOUNT + "/%5csecret.txt" }) {
                using var response = await SendAsync(client, HttpMethod.Put, MOUNT + "/result", JsonBody(new { source }, mediaType));
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Null(filesystem.GetEntry("/public/result"));
                Assert.NotNull(filesystem.GetEntry("/secret.txt"));
            }
        }
        [Theory]
        [InlineData("/files/../blocked.txt")]
        [InlineData("/files/%252e%252e/blocked.txt")]
        [InlineData("/files/folder%2f..%2f..%2fblocked.txt")]
        [InlineData("/files/%5c..%5cblocked.txt")]
        [InlineData("/files//")]
        public async Task RejectsInvalidRoutedPathsBeforeAccessingTheProvider(string path) {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(), app => app.MapGroup("/files"));
            await app.StartAsync(Token);
            // submit a decoded request directly to TestServer so URI canonicalization does not remove invalid segments
            var response = await app.GetTestServer().SendAsync(context => {
                context.Request.Method = HttpMethods.Put;
                context.Request.Path = path;
            }, Token);
            Assert.Equal(StatusCodes.Status400BadRequest, response.Response.StatusCode);
            Assert.Equal(0, Assert.Single(factory.Created).EntryCalls);
        }
        [Fact]
        public async Task HostGroupAuthorizationProtectsAllSixMethodsAndPreventsProviderAccess() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(), app => app.MapGroup("/files").RequireAuthorization(),
                services => AddTestAuthorization(services));
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Options, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch }) {
                using var rejected = await SendAsync(client, method, "/files");
                Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
                Assert.Equal(0, Assert.Single(factory.Created).EntryCalls);
            }
            using var authenticated = await SendAsync(client, HttpMethod.Get, "/files", identity: "user");
            Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);
        }
        [Fact]
        public async Task NamedHostPolicyForbidsAuthenticatedCallersWithoutPermission() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(), app => app.MapGroup("/files").RequireAuthorization(POLICY),
                services => AddTestAuthorization(services, authorization => authorization.AddPolicy(POLICY, policy =>
                    policy.RequireAuthenticatedUser().RequireClaim("permission", "writer"))));
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Options, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch }) {
                using var forbidden = await SendAsync(client, method, "/files", identity: "reader");
                Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
                Assert.Equal(0, Assert.Single(factory.Created).EntryCalls);
            }
            using var allowed = await SendAsync(client, HttpMethod.Put, "/files/entry.txt", new StringContent("allowed"), identity: "writer");
            Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        }
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ChildMountInheritsProtectedParentGroup(bool lateConvention) {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(), app => {
                var parent = app.MapGroup("/private");
                if (lateConvention) {
                    ((IEndpointConventionBuilder)parent).Finally(builder => builder.Metadata.Add(new AuthorizeAttribute(POLICY)));
                } else {
                    parent.RequireAuthorization(POLICY);
                }
                return parent.MapGroup("/files");
            }, services => AddTestAuthorization(services, authorization =>
                authorization.AddPolicy(POLICY, policy => policy.RequireClaim("permission", "writer"))));
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var rejected = await SendAsync(client, HttpMethod.Put, "/private/files/entry.txt", new StringContent("blocked"));
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            Assert.Equal(0, Assert.Single(factory.Created).EntryCalls);
            using var allowed = await SendAsync(client, HttpMethod.Put, "/private/files/entry.txt", new StringContent("allowed"), identity: "writer");
            Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        }
        [Fact]
        public async Task MountWithoutGroupPolicyInheritsHostFallbackPolicy() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(), configure: services => AddTestAuthorization(services, authorization => {
                authorization.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireClaim("permission", "writer").Build();
            }));
            await app.StartAsync(Token);
            using var client = app.GetTestClient();

            // exercise the host's challenge and forbid responses before any provider operation
            using var challenge = await SendAsync(client, HttpMethod.Put, "/entry.txt", new StringContent("blocked"));
            Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
            using var forbid = await SendAsync(client, HttpMethod.Put, "/entry.txt", new StringContent("blocked"), identity: "reader");
            Assert.Equal(HttpStatusCode.Forbidden, forbid.StatusCode);
            Assert.Equal(0, Assert.Single(factory.Created).EntryCalls);
            using var allowed = await SendAsync(client, HttpMethod.Put, "/entry.txt", new StringContent("allowed"), identity: "writer");
            Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        }
        [Fact]
        public async Task HostCanExplicitlyAllowAnonymousAccess() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, WritableOptions(),
                app => app.MapGroup("/files").RequireAuthorization().MapGroup("/public").AllowAnonymous(),
                services => AddTestAuthorization(services, authorization => {
                    authorization.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
                }));
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var allowed = await SendAsync(client, HttpMethod.Put, "/files/public/entry.txt", new StringContent("public"));
            Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        }
        [Fact]
        public async Task EndpointInstancesActivateAndDisposeTheirOwnProviders() {
            var factory = new TestFilesystemFactory();
            await using (var app = CreateHost(factory, WritableOptions(), app => {
                app.Services.GetRequiredKeyedService<FilesystemHttpEndpoint>("second").Map(app.MapGroup("/second"));
                return app.MapGroup("/first");
            }, services => services.AddKeyedSingleton("second", (provider, _) =>
                new FilesystemHttpEndpoint(provider.GetRequiredService<IFactoryByUrl<IFilesystem>>(), new("/", "mem:second"))))) {
                await app.StartAsync(Token);
                using var client = app.GetTestClient();
                using var first = await SendAsync(client, HttpMethod.Put, "/first/owned.txt", new StringContent("first"));
                Assert.Equal(HttpStatusCode.Created, first.StatusCode);
                using var second = await client.GetAsync("/second/owned.txt", Token);
                Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
                Assert.Equal(new[] { "mem:second", "mem:" }, factory.Urls);
                Assert.All(factory.Created, provider => Assert.Equal(0, provider.DisposeCalls));
            }
            Assert.Equal(2, factory.Created.Count);
            Assert.All(factory.Created, provider => Assert.Equal(1, provider.DisposeCalls));
        }
        [Fact]
        public void DisposingAnEndpointTwiceDisposesTheProviderOnce() {
            var factory = new TestFilesystemFactory();
            using var endpoint = new FilesystemHttpEndpoint(factory, WritableOptions());
            endpoint.Dispose();
            endpoint.Dispose();
            Assert.Equal(1, Assert.Single(factory.Created).DisposeCalls);
        }
        [Fact]
        public async Task DownloadsDisposeNonSeekableStreamsAndPropagateCancellation() {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/entry.txt", "entry");
            var normal = new ProbeStream(false);
            filesystem.OpenStream = () => normal;
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions());
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            Assert.Equal("entry", await client.GetStringAsync("/entry.txt", Token));
            await normal.Disposed.Task.WaitAsync(Token);

            // cancel a request while the provider stream is waiting for its first read
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var blocked = new ProbeStream(true);
            filesystem.OpenStream = () => blocked;
            var download = client.GetAsync("/entry.txt", cancellation.Token);
            await blocked.Reading.Task.WaitAsync(Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            await blocked.Disposed.Task.WaitAsync(Token);
            Assert.True(filesystem.ReadToken.IsCancellationRequested);
            Assert.True(blocked.ReadToken.IsCancellationRequested);
        }
        [Theory]
        [InlineData(false, HttpStatusCode.InternalServerError)]
        [InlineData(true, HttpStatusCode.Unauthorized)]
        public async Task ProviderExceptionsReturnGenericErrors(bool accessDenied, HttpStatusCode status) {
            const string privateDetail = "private credential and path";
            var filesystem = new ProbeFilesystem {
                EntryError = accessDenied ? new UnauthorizedAccessException(privateDetail) : new InvalidOperationException(privateDetail)
            };
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions());
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var response = await client.GetAsync("/entry.txt", Token);
            Assert.Equal(status, response.StatusCode);
            Assert.DoesNotContain("private", await response.Content.ReadAsStringAsync(Token));
        }
        [Fact]
        public async Task AbortsAFailedDownloadAfterTheResponseHasStarted() {
            var filesystem = new ProbeFilesystem();
            SaveText(filesystem, "/entry.txt", "entry");
            var failRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new ProbeStream(false, failRead.Task);
            filesystem.OpenStream = () => source;
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions());
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var response = await client.GetAsync("/entry.txt", HttpCompletionOption.ResponseHeadersRead, Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // force the provider to fail after the first bytes have reached the client
            await using var body = await response.Content.ReadAsStreamAsync(Token);
            var bytes = new byte[5];
            await body.ReadExactlyAsync(bytes, Token);
            Assert.Equal("entry", Encoding.UTF8.GetString(bytes));
            failRead.SetResult();
            var error = await Record.ExceptionAsync(() => body.CopyToAsync(Stream.Null, Token));
            Assert.NotNull(error);
            Assert.DoesNotContain("private credential", error.ToString());
            await source.Disposed.Task.WaitAsync(Token);
        }
        [Theory]
        [InlineData(OpenApiSpecVersion.OpenApi3_0, "3.0.")]
        [InlineData(OpenApiSpecVersion.OpenApi3_1, "3.1.")]
        public async Task ApiExplorerAndGeneratedOpenApiDiscoverOneOperationPerMethod(OpenApiSpecVersion version, string versionPrefix) {
            var factory = new TestFilesystemFactory();
            using var second = new FilesystemHttpEndpoint(factory, new("/", "mem:"));
            await using var app = CreateHost(factory, WritableOptions(),
                app => {
                    app.MapOpenApi();
                    second.Map(app.MapGroup("/archive"));
                    return app.MapGroup("/files");
                }, services => services.AddOpenApi(options => options.OpenApiVersion = version));
            await app.StartAsync(Token);

            // check both API Explorer and the document generated by a standalone ASP.NET Core host
            string[] methods = ["DELETE", "GET", "HEAD", "OPTIONS", "PATCH", "PUT"];
            var explorer = app.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>();
            var descriptions = explorer.ApiDescriptionGroups.Items.SelectMany(group => group.Items)
                .Where(item => item.RelativePath!.StartsWith("files/")).ToArray();
            Assert.Equal(methods, descriptions.Select(item => item.HttpMethod).Order());
            Assert.All(descriptions, item => Assert.Contains(item.ParameterDescriptions, parameter => parameter.Name == "filesystemPath"));
            using var client = app.GetTestClient();
            using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", Token));
            var root = document.RootElement;
            Assert.StartsWith(versionPrefix, root.GetProperty("openapi").GetString());
            var paths = root.GetProperty("paths");
            Assert.Equal(2, paths.EnumerateObject().Count());
            var path = paths.GetProperty("/files/{filesystemPath}");
            Assert.Equal(methods.Select(method => method.ToLowerInvariant()), path.EnumerateObject().Select(operation => operation.Name).Order());
            var archive = paths.GetProperty("/archive/{filesystemPath}");
            Assert.True(JsonElement.DeepEquals(path, archive));
            AssertSchemaReferences(root, root);
            Assert.All(path.EnumerateObject(), operation => {
                Assert.NotEmpty(operation.Value.GetProperty("summary").GetString()!);
                Assert.False(operation.Value.TryGetProperty("operationId", out _));
                var parameter = GetParameter(operation.Value, "filesystemPath", "path");
                Assert.True(parameter.GetProperty("required").GetBoolean());
                Assert.Contains("root", parameter.GetProperty("description").GetString());
                var responses = operation.Value.GetProperty("responses");
                Assert.Contains("filesystem provider denied access", responses.GetProperty("401").GetProperty("description").GetString());
                Assert.False(responses.TryGetProperty("403", out _));
                Assert.Equal(operation.Name != "options", responses.TryGetProperty("405", out _));
                Assert.All(responses.EnumerateObject(), response => {
                    var prefix = response.Value.GetProperty("headers").GetProperty(FilesystemHttp.HEADER_FS_PATH_PREFIX);
                    Assert.Contains("after the filesystem path is resolved", prefix.GetProperty("description").GetString());
                    Assert.False(prefix.TryGetProperty("required", out var required) && required.GetBoolean());
                });
            });
            var entry = AssertGetDocumentation(root, path.GetProperty("get"));
            AssertPutDocumentation(root, path.GetProperty("put"), entry);
            AssertPatchDocumentation(root, path.GetProperty("patch"), version);

            var delete = path.GetProperty("delete");
            var entryType = GetParameter(delete, FilesystemHttp.HEADER_FS_IF_ENTRY_FILE, "header");
            Assert.Equal(new[] { "file", "dir" }, Strings(entryType.GetProperty("schema").GetProperty("enum")));
            var head = path.GetProperty("head").GetProperty("responses").GetProperty("200");
            Assert.False(head.TryGetProperty("content", out _));
            Assert.Equal("int64", head.GetProperty("headers").GetProperty("Content-Length").GetProperty("schema").GetProperty("format").GetString());
            var options = path.GetProperty("options").GetProperty("responses").GetProperty("204");
            Assert.False(options.TryGetProperty("content", out _));
            Assert.Contains("writable provider", options.GetProperty("headers").GetProperty("Allow").GetProperty("description").GetString());

            // verify raw routing and provider isolation with OpenAPI enabled
            using var upload = new ByteArrayContent("file bytes"u8.ToArray());
            using var created = await SendAsync(client, HttpMethod.Put, "/files/item.txt", upload);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var fileEntry = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Token));
            using var directory = await SendAsync(client, HttpMethod.Get, "/files", accept: FilesystemHttp.MIMETYPE_FS_ENTRY);
            using var directoryEntry = JsonDocument.Parse(await directory.Content.ReadAsStringAsync(Token));
            Assert.Equal("file", fileEntry.RootElement.GetProperty("type").GetString());
            Assert.Equal("directory", directoryEntry.RootElement.GetProperty("type").GetString());
            foreach (var responseEntry in new[] { fileEntry.RootElement, directoryEntry.RootElement }) {
                Assert.Equal(Strings(entry.GetProperty("required")).Order(), responseEntry.EnumerateObject().Select(property => property.Name).Order());
            }
            Assert.Equal("file bytes", await client.GetStringAsync("/files/item.txt", Token));
            using var missing = await client.GetAsync("/archive/item.txt", Token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        // methods (private)
        private static JsonElement AssertGetDocumentation(JsonElement root, JsonElement get) {
            // validate query parameters and the four typed response representations
            var mode = GetParameter(get, "mode", "query").GetProperty("schema");
            Assert.Equal(Enum.GetNames<GetModes>(), Strings(mode.GetProperty("enum")));
            Assert.Equal(default(GetModes).ToString(), mode.GetProperty("default").GetString());
            var pattern = GetParameter(get, "pattern", "query");
            Assert.False(pattern.TryGetProperty("required", out var patternRequired) && patternRequired.GetBoolean());
            var feature = GetParameter(get, "feature", "query");
            Assert.False(feature.TryGetProperty("required", out var featureRequired) && featureRequired.GetBoolean());
            Assert.Contains("Required for capability checks", feature.GetProperty("description").GetString());
            Assert.Equal(Enum.GetNames<Features>(), Strings(feature.GetProperty("schema").GetProperty("enum")));
            Assert.Equal(new[] { "If-Modified-Since", "Range" }, get.GetProperty("parameters").EnumerateArray()
                .Where(parameter => parameter.GetProperty("in").GetString() == "header").Select(parameter => parameter.GetProperty("name").GetString()).Order());
            Assert.Contains(FilesystemHttp.MIMETYPE_FS_SUPPORTS, get.GetProperty("description").GetString());

            var responses = get.GetProperty("responses");
            var full = responses.GetProperty("200");
            string? description = full.GetProperty("description").GetString();
            Assert.Contains("JSON Boolean without a response Content-Type", description);
            Assert.Contains("empty body", description);
            var content = full.GetProperty("content");
            Assert.Equal(4, content.EnumerateObject().Count());
            AssertBinary(root, content.GetProperty("*/*").GetProperty("schema"));
            var entry = ReadSchema(root, content.GetProperty(FilesystemHttp.MIMETYPE_FS_ENTRY).GetProperty("schema"));
            var fields = entry.GetProperty("properties");
            Assert.Equal(new[] { "directory", "file" }, Strings(fields.GetProperty("type").GetProperty("enum")).Order());
            Assert.Equal("int64", fields.GetProperty("length").GetProperty("format").GetString());
            Assert.Equal("int32", fields.GetProperty("flags").GetProperty("format").GetString());
            Assert.Equal("date-time", fields.GetProperty("created").GetProperty("format").GetString());
            Assert.Equal("date-time", fields.GetProperty("modified").GetProperty("format").GetString());
            var entries = content.GetProperty(FilesystemHttp.MIMETYPE_FS_ENTRIES).GetProperty("schema");
            Assert.Equal("string", entries.GetProperty("type").GetString());
            Assert.Contains("one entry JSON object per line", entries.GetProperty("description").GetString(), StringComparison.OrdinalIgnoreCase);
            var metadata = content.GetProperty(FilesystemHttp.MIMETYPE_FS_METADATA).GetProperty("schema");
            Assert.Equal("object", metadata.GetProperty("type").GetString());
            Assert.Equal("string", metadata.GetProperty("additionalProperties").GetProperty("type").GetString());

            // verify headers only appear on responses that can emit them
            foreach (string status in new[] { "200", "304" }) {
                var headers = responses.GetProperty(status).GetProperty("headers");
                Assert.True(headers.TryGetProperty("Last-Modified", out _));
                Assert.True(headers.TryGetProperty("Cache-Control", out _));
                Assert.False(headers.TryGetProperty("Content-Length", out _));
            }
            var partial = responses.GetProperty("206");
            AssertBinary(root, partial.GetProperty("content").GetProperty("*/*").GetProperty("schema"));
            var rangeHeaders = partial.GetProperty("headers");
            Assert.True(rangeHeaders.TryGetProperty("Content-Range", out _));
            Assert.True(rangeHeaders.TryGetProperty("Content-Length", out _));
            Assert.False(rangeHeaders.TryGetProperty("Last-Modified", out _));
            Assert.True(responses.GetProperty("302").GetProperty("headers").TryGetProperty("Location", out _));
            Assert.True(responses.GetProperty("416").GetProperty("headers").TryGetProperty("Content-Range", out _));
            Assert.False(responses.GetProperty("304").TryGetProperty("content", out _));
            return entry;
        }
        private static void AssertPutDocumentation(JsonElement root, JsonElement put, JsonElement entry) {
            var body = put.GetProperty("requestBody");
            Assert.False(body.TryGetProperty("required", out var required) && required.GetBoolean());
            Assert.Contains("complete public HTTP path within this filesystem mount", body.GetProperty("description").GetString());
            var content = body.GetProperty("content");
            Assert.Equal(6, content.EnumerateObject().Count());
            AssertBinary(root, content.GetProperty("application/octet-stream").GetProperty("schema"));
            AssertBinary(root, content.GetProperty(FilesystemHttp.MIMETYPE_FS_APPEND).GetProperty("schema"));
            Assert.Contains("body is ignored", content.GetProperty(FilesystemHttp.MIMETYPE_FS_ENTRY_DIRECTORY)
                .GetProperty("schema").GetProperty("description").GetString());
            var copy = GetTransferProperties(root, content.GetProperty(FilesystemHttp.MIMETYPE_FS_COPY));
            Assert.Equal(new[] { "ignoreErrors", "overwrite", "recursive", "source", "tries" }, copy.EnumerateObject().Select(field => field.Name).Order());
            Assert.Equal(1, copy.GetProperty("tries").GetProperty("default").GetInt32());
            Assert.False(copy.GetProperty("overwrite").GetProperty("default").GetBoolean());
            Assert.False(copy.GetProperty("recursive").GetProperty("default").GetBoolean());
            var move = GetTransferProperties(root, content.GetProperty(FilesystemHttp.MIMETYPE_FS_MOVE));
            Assert.Equal(new[] { "ignoreErrors", "source" }, move.EnumerateObject().Select(field => field.Name).Order());
            var sync = GetTransferProperties(root, content.GetProperty(FilesystemHttp.MIMETYPE_FS_SYNC));
            Assert.Equal(new[] { "destinationExcludes", "ignoreErrors", "mode", "source", "sourceExcludes", "tries" },
                sync.EnumerateObject().Select(field => field.Name).Order());
            Assert.Equal(Enum.GetNames<SyncModes>(), Strings(sync.GetProperty("mode").GetProperty("enum")));
            Assert.Equal(default(SyncModes).ToString(), sync.GetProperty("mode").GetProperty("default").GetString());
            foreach (string name in new[] { "destinationExcludes", "sourceExcludes" }) {
                var excludes = sync.GetProperty(name);
                Assert.Equal("array", excludes.GetProperty("type").GetString());
                Assert.Equal("string", excludes.GetProperty("items").GetProperty("type").GetString());
                Assert.Empty(excludes.GetProperty("default").EnumerateArray());
            }
            foreach (string status in new[] { "200", "201" }) {
                var response = put.GetProperty("responses").GetProperty(status);
                Assert.Contains("empty transfer response", response.GetProperty("description").GetString());
                var schema = response.GetProperty("content").GetProperty(FilesystemHttp.MIMETYPE_FS_ENTRY).GetProperty("schema");
                Assert.True(schema.TryGetProperty("$ref", out _));
                Assert.True(JsonElement.DeepEquals(entry, ReadSchema(root, schema)));
            }
        }
        private static void AssertPatchDocumentation(JsonElement root, JsonElement patch, OpenApiSpecVersion version) {
            var body = patch.GetProperty("requestBody");
            Assert.True(body.GetProperty("required").GetBoolean());
            var content = body.GetProperty("content");
            var schema = ReadSchema(root, content.GetProperty("application/json").GetProperty("schema"));
            Assert.True(JsonElement.DeepEquals(schema, ReadSchema(root, content.GetProperty(FilesystemHttp.MIMETYPE_FS_ENTRY).GetProperty("schema"))));
            Assert.False(schema.TryGetProperty("required", out _));
            var fields = schema.GetProperty("properties");
            var metadata = fields.GetProperty("metadata");
            Assert.Equal("string", metadata.GetProperty("additionalProperties").GetProperty("type").GetString());
            var modified = fields.GetProperty("modified");
            Assert.Equal("date-time", modified.GetProperty("format").GetString());
            if (version == OpenApiSpecVersion.OpenApi3_0) {
                Assert.True(metadata.GetProperty("nullable").GetBoolean());
                Assert.True(modified.GetProperty("nullable").GetBoolean());
            } else {
                Assert.Contains("null", Strings(metadata.GetProperty("type")));
                Assert.Contains("null", Strings(modified.GetProperty("type")));
            }
            Assert.Contains("Metadata dictionary takes precedence over Modified", patch.GetProperty("description").GetString());
            Assert.False(patch.GetProperty("responses").GetProperty("200").TryGetProperty("content", out _));
        }
        private static JsonElement GetTransferProperties(JsonElement root, JsonElement mediaType) {
            var schema = ReadSchema(root, mediaType.GetProperty("schema"));
            Assert.Equal(new[] { "source" }, Strings(schema.GetProperty("required")));
            var properties = schema.GetProperty("properties");
            Assert.Equal("string", properties.GetProperty("source").GetProperty("type").GetString());
            Assert.False(properties.GetProperty("ignoreErrors").GetProperty("default").GetBoolean());
            return properties;
        }
        private static void AssertBinary(JsonElement root, JsonElement schema) {
            var binary = ReadSchema(root, schema);
            Assert.Equal("string", binary.GetProperty("type").GetString());
            Assert.Equal("binary", binary.GetProperty("format").GetString());
        }
        private static JsonElement ReadSchema(JsonElement root, JsonElement schema) {
            if (!schema.TryGetProperty("$ref", out var reference)) {
                return schema;
            }
            string? target = reference.GetString();
            Assert.StartsWith("#/components/schemas/", target);
            return root.GetProperty("components").GetProperty("schemas").GetProperty(target!.Split('/')[^1]);
        }
        private static void AssertSchemaReferences(JsonElement root, JsonElement value) {
            if (value.ValueKind == JsonValueKind.Object) {
                ReadSchema(root, value);
                foreach (var property in value.EnumerateObject()) {
                    AssertSchemaReferences(root, property.Value);
                }
            } else if (value.ValueKind == JsonValueKind.Array) {
                foreach (var item in value.EnumerateArray()) {
                    AssertSchemaReferences(root, item);
                }
            }
        }
        private static IEnumerable<string?> Strings(JsonElement values) {
            return values.EnumerateArray().Select(value => value.GetString());
        }
        private static JsonElement GetParameter(JsonElement operation, string name, string location) {
            return Assert.Single(operation.GetProperty("parameters").EnumerateArray(),
                parameter => parameter.GetProperty("name").GetString() == name && parameter.GetProperty("in").GetString() == location);
        }
        private static WebApplication CreateHost(TestFilesystemFactory factory, FilesystemHttpEndpoint.Options options,
            Func<WebApplication, IEndpointRouteBuilder>? map = null, Action<IServiceCollection>? configure = null) {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IFactoryByUrl<IFilesystem>>(factory);
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton<FilesystemHttpEndpoint>();
            configure?.Invoke(builder.Services);
            var app = builder.Build();
            var endpoints = map?.Invoke(app) ?? app;
            app.Services.GetRequiredService<FilesystemHttpEndpoint>().Map(endpoints);
            return app;
        }
        private static IEndpointRouteBuilder MapNested(WebApplication app) {
            app.UsePathBase("/gateway");
            app.UseRouting();
            return app.MapGroup("/shares").MapGroup("/team files");
        }
        private static FilesystemHttpEndpoint.Options WritableOptions(string path = "/") {
            return new(path, "mem:") { Mode = Modes.ReadWrite };
        }
        private static void AddTestAuthorization(IServiceCollection services, Action<AuthorizationOptions>? configure = null) {
            services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("test", _ => { });
            services.AddAuthorization(configure ?? (_ => { }));
        }
        private static void SaveText(IFilesystem filesystem, string path, string value) {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value));
            filesystem.SaveFile(path, stream, new());
        }
        private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, HttpContent? content = null,
            string? accept = null, string? identity = null) {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            if (accept != null) {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            }
            if (identity != null) {
                request.Headers.Add("X-Test-Identity", identity);
            }
            return await client.SendAsync(request, Token);
        }
        private static StringContent JsonBody<T>(T body, string mediaType) {
            return new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, mediaType);
        }
        private static string Prefix(HttpResponseMessage response) {
            return Assert.Single(response.Headers.GetValues(FilesystemHttp.HEADER_FS_PATH_PREFIX));
        }
        private static async Task<EntryDTO> ReadEntryAsync(HttpResponseMessage response) {
            return EntryDTO.FromJson(await response.Content.ReadAsStringAsync(Token));
        }

        private sealed class TestFilesystemFactory(Func<string, ProbeFilesystem>? activate = null) : IFactoryByUrl<IFilesystem> {

            // props
            public List<string> Urls { get; } = [];
            public List<ProbeFilesystem> Created { get; } = [];

            // methods
            public IFilesystem Create(string url) {
                var filesystem = activate?.Invoke(url) ?? new ProbeFilesystem();
                Urls.Add(url);
                Created.Add(filesystem);
                return filesystem;
            }
        }

        private sealed class ProbeFilesystem() : FilesystemMem(false, false), IFilesystem {

            // props
            public int EntryCalls { get; private set; }
            public int DisposeCalls { get; private set; }
            public Exception? EntryError { get; init; }
            public Func<Stream>? OpenStream { get; set; }
            public CancellationToken ReadToken { get; private set; }
            public LoadReadStreamSettings? ReadSettings { get; private set; }

            // methods
            public override Entry? GetEntry(string path) {
                EntryCalls++;
                return EntryError == null ? base.GetEntry(path) : throw EntryError;
            }
            public override void Dispose() {
                DisposeCalls++;
                base.Dispose();
            }
            Task<Stream> IFilesystemAsync.LoadReadStreamAsync(string path, LoadReadStreamSettings settings, CancellationToken cancellationToken) {
                ReadToken = cancellationToken;
                ReadSettings = settings;
                return OpenStream == null ? base.LoadReadStreamAsync(path, settings, cancellationToken) : Task.FromResult(OpenStream());
            }
        }

        private sealed class ProbeStream(bool block, Task? failAfterRead = null) : Stream {

            // vars
            private readonly MemoryStream mContent = new(Encoding.UTF8.GetBytes("entry"));

            // props
            public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken ReadToken { get; private set; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            // methods
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
                ReadToken = cancellationToken;
                Reading.TrySetResult();
                if (failAfterRead != null && mContent.Position == mContent.Length) {
                    return new ValueTask<int>(FailReadAsync(failAfterRead, cancellationToken));
                }
                return block ? new ValueTask<int>(WaitForCancellationAsync(cancellationToken)) : mContent.ReadAsync(buffer, cancellationToken);
            }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() => throw new NotSupportedException();
            protected override void Dispose(bool disposing) {
                if (disposing) {
                    mContent.Dispose();
                    Disposed.TrySetResult();
                }
                base.Dispose(disposing);
            }

            // methods (private)
            private static async Task<int> WaitForCancellationAsync(CancellationToken cancellationToken) {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            private static async Task<int> FailReadAsync(Task signal, CancellationToken cancellationToken) {
                await signal.WaitAsync(cancellationToken);
                throw new IOException("private credential and path");
            }
        }

        private sealed class TestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {

            // methods
            protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
                string identity = Request.Headers["X-Test-Identity"].ToString();
                if (identity.Length == 0) {
                    return Task.FromResult(AuthenticateResult.NoResult());
                }
                var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("permission", identity)], Scheme.Name));
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
            }
        }
    }
}
