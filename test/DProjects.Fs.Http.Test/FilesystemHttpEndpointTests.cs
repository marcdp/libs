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
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
                Assert.Equal("", options.AuthorizationPolicy);
                Assert.False(options.AllowAnonymous);
                Assert.True(options.AllowIfNotModifiedHeader);
                Assert.False(options.AllowDefaultDocument);
            });
            Assert.Throws<ArgumentException>(() => new FilesystemHttpEndpoint(factory, new("/../public", "mem:")));
            Assert.Throws<ArgumentOutOfRangeException>(() => new FilesystemHttpEndpoint(factory, new() { Mode = (Modes)int.MaxValue }));
            Assert.Throws<ArgumentException>(() => new FilesystemHttpEndpoint(factory, new() { AllowAnonymous = true, AuthorizationPolicy = POLICY }));
            Assert.Empty(factory.Created);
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
                new("/", "mem:") { AllowAnonymous = true, AllowDefaultDocument = true }, MapNested);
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
                new("/", "mem:") { AllowAnonymous = true, AllowDefaultDocument = true }, app => {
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
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), new("/", "mem:") { AllowAnonymous = true, Mode = mode });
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
        public async Task DefaultAuthorizationProtectsAllSixMethodsAndPreventsProviderAccess() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, new("/", "mem:"), configure: services => {
                AddTestAuthorization(services, authorization => {
                    authorization.DefaultPolicy = new AuthorizationPolicyBuilder().RequireAssertion(_ => true).Build();
                });
            });
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Options, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch }) {
                using var rejected = await SendAsync(client, method, "/");
                Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
                Assert.Equal(0, Assert.Single(factory.Created).EntryCalls);
            }
            using var authenticated = await SendAsync(client, HttpMethod.Get, "/", identity: "user");
            Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);
        }
        [Fact]
        public async Task NamedPoliciesApplyInAdditionToAuthentication() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, new("/", "mem:") { AuthorizationPolicy = POLICY }, configure: services => {
                AddTestAuthorization(services, authorization => authorization.AddPolicy(POLICY, policy =>
                    policy.RequireAssertion(context => !context.User.Identities.Any(identity => identity.IsAuthenticated) ||
                        context.User.HasClaim("permission", "writer"))));
            });
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var unauthorized = await SendAsync(client, HttpMethod.Get, "/");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            using var forbidden = await SendAsync(client, HttpMethod.Get, "/", identity: "reader");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal(0, Assert.Single(factory.Created).EntryCalls);
            using var authenticated = await SendAsync(client, HttpMethod.Get, "/", identity: "writer");
            Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);
        }
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnonymousOptionPreservesProtectedParentGroups(bool lateConvention) {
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
        public async Task EndpointInstancesActivateAndDisposeTheirOwnProviders() {
            var factory = new TestFilesystemFactory();
            await using (var app = CreateHost(factory, WritableOptions(), app => {
                app.Services.GetRequiredKeyedService<FilesystemHttpEndpoint>("second").Map(app.MapGroup("/second"));
                return app.MapGroup("/first");
            }, services => services.AddKeyedSingleton("second", (provider, _) =>
                new FilesystemHttpEndpoint(provider.GetRequiredService<IFactoryByUrl<IFilesystem>>(), new("/", "mem:second") { AllowAnonymous = true })))) {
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
        [Fact]
        public async Task ProviderExceptionsReturnGenericErrors() {
            var filesystem = new ProbeFilesystem { EntryError = new InvalidOperationException("private credential and path") };
            await using var app = CreateHost(new TestFilesystemFactory(_ => filesystem), WritableOptions());
            await app.StartAsync(Token);
            using var client = app.GetTestClient();
            using var response = await client.GetAsync("/entry.txt", Token);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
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
        [Fact]
        public async Task ApiExplorerAndGeneratedOpenApiDiscoverOneOperationPerMethod() {
            var factory = new TestFilesystemFactory();
            await using var app = CreateHost(factory, new("/", "mem:"),
                app => {
                    app.MapOpenApi();
                    return app.MapGroup("/files");
                }, services => {
                    AddTestAuthorization(services);
                    services.AddOpenApi();
                });
            await app.StartAsync(Token);

            // check both API Explorer and the document generated by a standalone ASP.NET Core host
            string[] methods = ["DELETE", "GET", "HEAD", "OPTIONS", "PATCH", "PUT"];
            var explorer = app.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>();
            var descriptions = explorer.ApiDescriptionGroups.Items.SelectMany(group => group.Items).Where(item => item.RelativePath!.StartsWith("files/"));
            Assert.Equal(methods, descriptions.Select(item => item.HttpMethod).Order());
            Assert.All(descriptions, item => Assert.Contains(item.ParameterDescriptions, parameter => parameter.Name == "filesystemPath"));
            using var client = app.GetTestClient();
            using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", Token));
            var path = document.RootElement.GetProperty("paths").GetProperty("/files/{filesystemPath}");
            Assert.Equal(methods.Select(method => method.ToLowerInvariant()), path.EnumerateObject().Select(operation => operation.Name).Order());
            Assert.All(path.EnumerateObject(), operation => {
                var value = operation.Value;
                Assert.NotEmpty(value.GetProperty("summary").GetString()!);
                Assert.Contains(FilesystemHttp.HEADER_FS_PATH_PREFIX, value.GetProperty("description").GetString());
                Assert.True(value.GetProperty("responses").TryGetProperty("405", out _));
            });
            Assert.Contains(FilesystemHttp.MIMETYPE_FS_APPEND, path.GetProperty("put").GetProperty("description").GetString());
            Assert.True(path.GetProperty("get").GetProperty("responses").GetProperty("206").GetProperty("content").TryGetProperty("application/octet-stream", out _));
        }

        // methods (private)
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
            return new(path, "mem:") { AllowAnonymous = true, Mode = Modes.ReadWrite };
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
