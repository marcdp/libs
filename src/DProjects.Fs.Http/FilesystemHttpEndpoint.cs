using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DProjects.Factories;
using DProjects.Fs.Extensions;
using DProjects.Utils;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace DProjects.Fs.Http {

    public class FilesystemHttpEndpoint : IDisposable {

        public enum Modes {
            ReadWrite,
            ReadOnly,
            WriteOnly
        }

        public class Options {

            // props
            public string FilesystemUrl { get; init; } = "";
            public string FilesystemPath { get; init; } = "/";
            public Modes Mode { get; init; } = Modes.ReadOnly;
            public bool AllowIfNotModifiedHeader { get; init; } = true;
            public bool AllowDefaultDocument { get; init; } = false;

            // ctor
            public Options() { }
            public Options(string path, string url) {
                FilesystemPath = path;
                FilesystemUrl = url;
            }
        }

        // consts
        private const string ROUTE = "/{**filesystemPath}";
        private const string BINARY = "application/octet-stream";
        private const string ANY_MEDIA_TYPE = "*/*";
        private const string MOUNT_HEADER_DESCRIPTION = "Complete public filesystem mount, including any upstream PathBase. " +
            "Present after the filesystem path is resolved.";
        private const string ALLOW_DESCRIPTION = "Includes OPTIONS. GET and HEAD require a read-enabled mode. " +
            "PUT, DELETE and PATCH require a write-enabled mode and a writable provider.";

        // vars
        private readonly Options mOptions;
        private readonly string mFilesystemPath;
        private readonly IFilesystem mFilesystem;
        private int mDisposed;

        // props
        private bool CanRead => mOptions.Mode != Modes.WriteOnly;
        private bool CanWrite => mOptions.Mode != Modes.ReadOnly && !mFilesystem.IsReadonly;

        // ctor
        public FilesystemHttpEndpoint(IFactoryByUrl<IFilesystem> fsFactory, Options options) {
            // validate all configuration before acquiring the owned provider
            ArgumentNullException.ThrowIfNull(fsFactory);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(options.FilesystemUrl);
            if (!Enum.IsDefined(options.Mode)) {
                throw new ArgumentOutOfRangeException(nameof(options), "Invalid filesystem endpoint mode.");
            }
            mOptions = options;
            mFilesystemPath = PathUtils.NormalizeStrict(options.FilesystemPath);
            mFilesystem = fsFactory.Create(options.FilesystemUrl) ?? throw new InvalidOperationException("The filesystem factory returned no filesystem.");
        }

        // methods
        public void Map(IEndpointRouteBuilder endpoints) {
            ArgumentNullException.ThrowIfNull(endpoints);
            ObjectDisposedException.ThrowIf(mDisposed != 0, this);

            // register one operation per HTTP method at the same catch-all route
            Describe(endpoints.MapGet(ROUTE, (HttpContext context, string? filesystemPath) => HandleAsync(context, filesystemPath, GetAsync)),
                "Read filesystem content or information",
                "Select entry JSON, a listing or metadata by sending its response media type in Accept. " +
                $"Use {FilesystemHttp.MIMETYPE_FS_SUPPORTS} in Accept to check a feature. Otherwise GET serves file content or an enabled index.html.")
                .WithMetadata(new ProducesResponseTypeAttribute(StatusCodes.Status200OK) {
                    Description = "File bytes use a filename-derived media type. A listing is newline-delimited entry JSON. " +
                        "A capability check returns a JSON Boolean without a response Content-Type. " +
                        "A directory content request returns an empty body if default document serving is disabled or no index.html file exists."
                })
                .Produces<Stream>(StatusCodes.Status206PartialContent, BINARY)
                .WithMetadata(
                    new ProducesResponseTypeAttribute(StatusCodes.Status302Found) {
                        Description = "With default document serving enabled and an index.html present, redirect to the directory URL with a trailing slash."
                    },
                    new ProducesResponseTypeAttribute(StatusCodes.Status304NotModified) { Description = "The file has not changed since If-Modified-Since." },
                    new ProducesResponseTypeAttribute(StatusCodes.Status416RangeNotSatisfiable) { Description = "The byte interval cannot be satisfied." })
                .AddOpenApiOperationTransformer(DescribeGet);
            Describe(endpoints.MapMethods(ROUTE, [HttpMethods.Head], (HttpContext context, string? filesystemPath) =>
                HandleAsync(context, filesystemPath, HeadAsync)), "Check filesystem entry existence",
                "HEAD returns the entry's filename-derived Content-Type and length. All HEAD responses have an empty body.")
                .Produces(StatusCodes.Status200OK)
                .AddOpenApiOperationTransformer((operation, _, _) => {
                    AddResponseHeader(operation.Responses!["200"], HeaderNames.ContentLength, "Entry length in bytes.",
                        new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64" });
                    return Task.CompletedTask;
                });
            Describe(endpoints.MapMethods(ROUTE, [HttpMethods.Options], (HttpContext context, string? filesystemPath) =>
                HandleAsync(context, filesystemPath, OptionsAsync)), "Discover available filesystem methods",
                "OPTIONS returns the allowed methods for an existing entry.", canBeDisabled: false)
                .Produces(StatusCodes.Status204NoContent)
                .AddOpenApiOperationTransformer((operation, _, _) => {
                    AddResponseHeader(operation.Responses!["204"], HeaderNames.Allow, ALLOW_DESCRIPTION);
                    return Task.CompletedTask;
                });
            Describe(endpoints.MapPut(ROUTE, (HttpContext context, string? filesystemPath) => HandleAsync(context, filesystemPath, PutAsync)),
                "Create, replace, append or transfer filesystem content",
                "Content-Type selects append, directory creation, copy, move or sync. With any other or omitted Content-Type, PUT uploads raw bytes.")
                .WithMetadata(
                    new ProducesResponseTypeAttribute(StatusCodes.Status200OK) {
                        Description = "The destination already existed. Returns entry JSON for an upload or directory operation, or an empty transfer response."
                    },
                    new ProducesResponseTypeAttribute(StatusCodes.Status201Created) {
                        Description = "The destination was created. Returns entry JSON for an upload or directory operation, or an empty transfer response."
                    })
                .Produces(StatusCodes.Status415UnsupportedMediaType)
                .AddOpenApiOperationTransformer(DescribePut);
            Describe(endpoints.MapDelete(ROUTE, (HttpContext context, string? filesystemPath) => HandleAsync(context, filesystemPath, DeleteAsync)),
                "Delete a filesystem entry", "A successful deletion returns an empty body.")
                .Produces(StatusCodes.Status200OK)
                .AddOpenApiOperationTransformer((operation, _, _) => {
                    operation.Parameters!.Add(new OpenApiParameter {
                        Name = FilesystemHttp.HEADER_FS_IF_ENTRY_FILE, In = ParameterLocation.Header,
                        Description = "Use file for file deletion or dir for directory deletion. Omit the header for generic deletion.",
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create("file"), JsonValue.Create("dir")] }
                    });
                    return Task.CompletedTask;
                });
            Describe(endpoints.MapPatch(ROUTE, (HttpContext context, string? filesystemPath) => HandleAsync(context, filesystemPath, PatchAsync)),
                "Update filesystem metadata or modification time",
                "A non-null Metadata dictionary takes precedence over Modified. If both are null or omitted, the entry is unchanged. " +
                "Other media types with a +json suffix are also accepted. Success returns an empty body.")
                .Produces(StatusCodes.Status200OK)
                .Produces(StatusCodes.Status415UnsupportedMediaType)
                .AddOpenApiOperationTransformer(async (operation, context, token) => {
                    var schema = await context.GetOrCreateSchemaAsync(typeof(FilesystemHttp.PatchRequest), cancellationToken: token);
                    operation.RequestBody = new OpenApiRequestBody {
                        Required = true,
                        Content = new Dictionary<string, OpenApiMediaType> {
                            ["application/json"] = new() { Schema = schema },
                            [FilesystemHttp.MIMETYPE_FS_ENTRY] = new() { Schema = schema }
                        }
                    };
                });
        }
        public void Dispose() {
            // let the owner release the provider once even if disposal is repeated
            if (Interlocked.Exchange(ref mDisposed, 1) == 0) {
                mFilesystem.Dispose();
            }
        }

        // methods (private)
        private static RouteHandlerBuilder Describe(RouteHandlerBuilder route, string summary, string description, bool canBeDisabled = true) {
            if (canBeDisabled) {
                route.Produces(StatusCodes.Status405MethodNotAllowed);
            }
            return route.WithTags("Filesystem").WithSummary(summary)
                .WithDescription(description)
                .Produces(StatusCodes.Status400BadRequest)
                .WithMetadata(new ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized) {
                    Description = "The filesystem provider denied access to the operation."
                })
                .Produces(StatusCodes.Status404NotFound)
                .Produces(StatusCodes.Status500InternalServerError)
                .AddOpenApiOperationTransformer((operation, context, _) => {
                    var path = (OpenApiParameter)operation.Parameters!.Single(parameter => parameter.Name == "filesystemPath");
                    path.Description = "Path relative to the filesystem mount. It can span multiple directory segments. Use the mount URL to address the root.";
                    path.Required = true;
                    foreach (var responseType in context.Description.SupportedResponseTypes) {
                        if (operation.Responses!.TryGetValue(responseType.StatusCode.ToString(), out var response)) {
                            AddResponseHeader(response, FilesystemHttp.HEADER_FS_PATH_PREFIX, MOUNT_HEADER_DESCRIPTION);
                        }
                    }
                    if (canBeDisabled && operation.Responses!.TryGetValue("405", out var disabled)) {
                        AddResponseHeader(disabled, HeaderNames.Allow, ALLOW_DESCRIPTION);
                    }
                    return Task.CompletedTask;
                });
        }
        private static Task DescribeGet(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken token) {
            // describe the query options and conditional download headers on the single GET
            operation.Parameters!.Add(new OpenApiParameter {
                Name = "mode", In = ParameterLocation.Query, Description = "Directory listing mode. Names are case-insensitive.",
                Schema = new OpenApiSchema {
                    Type = JsonSchemaType.String, Enum = [.. Enum.GetNames<GetModes>().Select(name => JsonValue.Create(name))],
                    Default = JsonValue.Create(default(GetModes).ToString())
                }
            });
            operation.Parameters.Add(new OpenApiParameter {
                Name = "pattern", In = ParameterLocation.Query, Description = "Optional directory listing filter.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            });
            operation.Parameters.Add(new OpenApiParameter {
                Name = "feature", In = ParameterLocation.Query, Description = "Required for capability checks. Names are case-insensitive.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [.. Enum.GetNames<Features>().Select(name => JsonValue.Create(name))] }
            });
            operation.Parameters.Add(new OpenApiParameter {
                Name = HeaderNames.Range, In = ParameterLocation.Header, Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                Description = "Single byte interval for file content. Supports closed, open-ended and suffix ranges. " +
                    "Malformed ranges, other units and multiple intervals are ignored."
            });
            operation.Parameters.Add(new OpenApiParameter {
                Name = HeaderNames.IfModifiedSince, In = ParameterLocation.Header, Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                Description = "HTTP date for a non-range file download when conditional GET is enabled. " +
                    "Returns 304 if the file modification time, at second precision, is at or before this date."
            });

            var responses = operation.Responses!;
            var partial = ((OpenApiResponse)responses["206"]).Content!;
            var download = partial[BINARY];
            partial.Remove(BINARY);
            partial[ANY_MEDIA_TYPE] = download;
            var full = (OpenApiResponse)responses["200"];
            full.Content = new Dictionary<string, OpenApiMediaType> {
                [ANY_MEDIA_TYPE] = download,
                [FilesystemHttp.MIMETYPE_FS_ENTRY] = new() { Schema = GetEntrySchema(context.Document!) },
                [FilesystemHttp.MIMETYPE_FS_ENTRIES] = new() {
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String, Description = "One entry JSON object per line. An empty listing has no lines." }
                },
                [FilesystemHttp.MIMETYPE_FS_METADATA] = new() {
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Object, AdditionalProperties = new OpenApiSchema { Type = JsonSchemaType.String } }
                }
            };
            foreach (string status in new[] { "200", "304" }) {
                AddResponseHeader(responses[status], HeaderNames.LastModified, "File modification time as an HTTP date when conditional GET is enabled.");
                AddResponseHeader(responses[status], HeaderNames.CacheControl, "no-cache when conditional GET is enabled for a non-range download.");
            }
            AddResponseHeader(responses["206"], HeaderNames.ContentRange, "Returned byte interval and total file length.");
            AddResponseHeader(responses["206"], HeaderNames.ContentLength, "Number of bytes in the returned interval.",
                new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64" });
            AddResponseHeader(responses["302"], HeaderNames.Location, "Public directory URL with a trailing slash and the original query string.");
            AddResponseHeader(responses["416"], HeaderNames.ContentRange, "Unsatisfied range and total file length, in the form bytes */length.");
            return Task.CompletedTask;
        }
        private static async Task DescribePut(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken token) {
            // document body representations without adding content-type routing constraints
            var binary = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
            operation.RequestBody = new OpenApiRequestBody {
                Description = "Upload or append file bytes, create a directory, or send a copy, move or sync request. " +
                    "The transfer source is the complete public HTTP path within this filesystem mount, including any upstream PathBase. " +
                    "With the default JSON settings, sync mode accepts its enum name or integer equivalent.",
                Content = new Dictionary<string, OpenApiMediaType> {
                    [BINARY] = new() { Schema = binary },
                    [FilesystemHttp.MIMETYPE_FS_APPEND] = new() { Schema = binary },
                    [FilesystemHttp.MIMETYPE_FS_ENTRY_DIRECTORY] = new() { Schema = new OpenApiSchema { Description = "The body is ignored." } },
                    [FilesystemHttp.MIMETYPE_FS_COPY] = new() { Schema = await DescribeTransfer(new FilesystemHttp.CopyRequest(), context, token) },
                    [FilesystemHttp.MIMETYPE_FS_MOVE] = new() { Schema = await DescribeTransfer(new FilesystemHttp.MoveRequest(), context, token) },
                    [FilesystemHttp.MIMETYPE_FS_SYNC] = new() { Schema = await DescribeTransfer(new FilesystemHttp.SyncRequest(), context, token) }
                }
            };
            var entry = GetEntrySchema(context.Document!);
            foreach (string status in new[] { "200", "201" }) {
                ((OpenApiResponse)operation.Responses![status]).Content = new Dictionary<string, OpenApiMediaType> {
                    [FilesystemHttp.MIMETYPE_FS_ENTRY] = new() { Schema = entry }
                };
            }
        }
        private static async Task<OpenApiSchema> DescribeTransfer<T>(T defaults, OpenApiOperationTransformerContext context, CancellationToken token) {
            var schema = await context.GetOrCreateSchemaAsync(typeof(T), cancellationToken: token);
            if (schema.Properties is not { } properties) {
                return schema;
            }
            // use the host's HTTP JSON names and serialization for defaults
            var jsonOptions = context.ApplicationServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
            const string source = nameof(FilesystemHttp.CopyRequest.Source);
            string sourceName = jsonOptions.PropertyNamingPolicy?.ConvertName(source) ?? source;
            schema.Required ??= new HashSet<string>();
            schema.Required.Add(sourceName);
            foreach (var property in JsonSerializer.SerializeToElement(defaults, jsonOptions).EnumerateObject()) {
                if (property.Name != sourceName && properties.TryGetValue(property.Name, out var propertySchema) && propertySchema is OpenApiSchema value) {
                    value.Default = JsonNode.Parse(property.Value.GetRawText());
                }
            }
            return schema;
        }
        private static OpenApiSchemaReference GetEntrySchema(OpenApiDocument document) {
            // match EntryDTO.ToJson independently of the host's JSON serialization options
            const string id = "DProjectsFilesystemEntry";
            if (document.Components?.Schemas?.ContainsKey(id) != true) {
                var properties = new Dictionary<string, IOpenApiSchema> {
                    ["path"] = new OpenApiSchema { Type = JsonSchemaType.String },
                    ["length"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64" },
                    ["created"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
                    ["modified"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
                    ["type"] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create("file"), JsonValue.Create("directory")] },
                    ["etag"] = new OpenApiSchema { Type = JsonSchemaType.String },
                    ["flags"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" }
                };
                document.AddComponent(id, new OpenApiSchema {
                    Type = JsonSchemaType.Object, Properties = properties, Required = properties.Keys.ToHashSet()
                });
            }
            return new OpenApiSchemaReference(id, document);
        }
        private static void AddResponseHeader(IOpenApiResponse response, string name, string description, OpenApiSchema? schema = null) {
            if (response is OpenApiResponse inline) {
                inline.Headers ??= new Dictionary<string, IOpenApiHeader>();
                inline.Headers[name] = new OpenApiHeader { Description = description, Schema = schema ?? new OpenApiSchema { Type = JsonSchemaType.String } };
            }
        }
        private async Task HandleAsync(HttpContext context, string? filesystemPath, Func<HttpContext, RequestPaths, Task> operation) {
            try {
                // resolve and validate the filesystem path before invoking the selected operation
                context.RequestAborted.ThrowIfCancellationRequested();
                var paths = ResolvePaths(context, filesystemPath);
                context.Response.Headers[FilesystemHttp.HEADER_FS_PATH_PREFIX] = paths.MountUri;
                await operation(context, paths);
            } catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) {
                context.Abort();
            } catch (BadHttpRequestException exception) {
                await WriteErrorAsync(context, exception.StatusCode);
            } catch (UnauthorizedAccessException) {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized);
            } catch (Exception exception) {
                var logger = context.RequestServices.GetRequiredService<ILogger<IFilesystem>>();
                logger.LogError("Filesystem HTTP operation {Method} failed with {ExceptionType}.", context.Request.Method, exception.GetType().Name);
                await WriteErrorAsync(context, StatusCodes.Status500InternalServerError);
            }
        }
        private async Task GetAsync(HttpContext context, RequestPaths paths) {
            if (!CanRead) {
                await WriteMethodNotAllowedAsync(context);
                return;
            }

            // resolve protocol variants before considering a directory's default document
            var entry = await mFilesystem.GetEntryAsync(paths.ProviderPath, context.RequestAborted);
            if (entry == null) {
                await WriteStatusAsync(context, StatusCodes.Status404NotFound);
                return;
            }
            var accept = context.Request.Headers.Accept;
            switch (accept.Count == 0 ? null : accept[0]) {
                case FilesystemHttp.MIMETYPE_FS_ENTRY:
                    await WriteEntryAsync(context, entry);
                    break;
                case FilesystemHttp.MIMETYPE_FS_ENTRIES:
                    await WriteEntriesAsync(context, paths.ProviderPath);
                    break;
                case FilesystemHttp.MIMETYPE_FS_METADATA:
                    await WriteMetadataAsync(context, paths.ProviderPath);
                    break;
                case FilesystemHttp.MIMETYPE_FS_SUPPORTS:
                    await WriteSupportsAsync(context, paths.ProviderPath);
                    break;
                default:
                    await GetContentAsync(context, paths, entry);
                    break;
            }
        }
        private async Task WriteEntriesAsync(HttpContext context, string path) {
            // keep the existing listing filters and flush each entry as newline-delimited JSON
            Enum.TryParse<GetModes>(context.Request.Query["mode"].ToString(), true, out var mode);
            string pattern = context.Request.Query["pattern"].ToString();
            var token = context.RequestAborted;
            context.Response.ContentType = FilesystemHttp.MIMETYPE_FS_ENTRIES;
            await foreach (var child in mFilesystem.GetEntriesAsync(path, mode, pattern.Length == 0 ? null : pattern, token).WithCancellation(token)) {
                await context.Response.WriteAsync(child.ToJson(UnbuildPath(child.Path)) + "\n", token);
            }
        }
        private async Task WriteMetadataAsync(HttpContext context, string path) {
            var metadata = await mFilesystem.GetMetadataAsync(path, context.RequestAborted);
            context.Response.ContentType = FilesystemHttp.MIMETYPE_FS_METADATA;
            await context.Response.WriteAsync(JsonSerializer.Serialize(metadata), context.RequestAborted);
        }
        private async Task WriteSupportsAsync(HttpContext context, string path) {
            if (!Enum.TryParse<Features>(context.Request.Query["feature"].ToString(), true, out var feature)) {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            bool supported = await mFilesystem.SupportsAsync(path, feature, context.RequestAborted);
            await context.Response.WriteAsync(JsonSerializer.Serialize(supported), context.RequestAborted);
        }
        private async Task GetContentAsync(HttpContext context, RequestPaths paths, Entry entry) {
            string path = paths.ProviderPath;
            if (entry.IsDirectory()) {
                // keep a directory response empty unless it contains a default file
                if (!mOptions.AllowDefaultDocument) {
                    return;
                }
                path = PathUtils.Combine(path, "index.html");
                var defaultEntry = await mFilesystem.GetEntryAsync(path, context.RequestAborted);
                if (defaultEntry == null || !defaultEntry.IsFile()) {
                    return;
                }
                if (context.Request.Path.Value?.EndsWith("/", StringComparison.Ordinal) != true) {
                    string publicPath = paths.MountUri + EscapePath(paths.RelativePath);
                    context.Response.Redirect(publicPath + "/" + context.Request.QueryString.ToUriComponent());
                    return;
                }
                entry = defaultEntry;
            }
            await DownloadAsync(context, path, entry);
        }
        private async Task DownloadAsync(HttpContext context, string path, Entry entry) {
            var response = context.Response;
            var settings = new LoadReadStreamSettings();
            if (TryGetRange(context.Request.Headers.Range, entry.Length, out var from, out var to)) {
                // let the provider read the requested interval without seeking in its stream
                if (from > to) {
                    response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                    response.Headers.ContentRange = new ContentRangeHeaderValue(entry.Length).ToString();
                    return;
                }
                settings.Offset = from;
                settings.Length = to - from + 1;
                response.StatusCode = StatusCodes.Status206PartialContent;
                response.Headers.ContentRange = new ContentRangeHeaderValue(from, to, entry.Length).ToString();
                response.ContentLength = settings.Length;
            } else if (mOptions.AllowIfNotModifiedHeader) {
                // HTTP dates have second precision and use UTC
                var modified = new DateTimeOffset(entry.Modified.ToUniversalTime());
                modified = modified.AddTicks(-(modified.Ticks % TimeSpan.TicksPerSecond));
                response.Headers.CacheControl = HttpUtils.CACHE_CONTROL_NO_CACHE;
                response.Headers.LastModified = HeaderUtilities.FormatDate(modified);
                if (HeaderUtilities.TryParseDate(context.Request.Headers.IfModifiedSince.ToString(), out var since) && modified <= since) {
                    response.StatusCode = StatusCodes.Status304NotModified;
                    return;
                }
            }
            var token = context.RequestAborted;
            await using var stream = await mFilesystem.LoadReadStreamAsync(path, settings, token);
            response.ContentType = GetContentType(entry);
            await stream.CopyToAsync(response.Body, token);
        }
        private static bool TryGetRange(string? header, long length, out long from, out long to) {
            // ignore unsupported units, malformed headers, and multiple intervals
            from = 0;
            to = -1;
            if (!RangeHeaderValue.TryParse(header, out var range) || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                range.Ranges.Count != 1) {
                return false;
            }
            var interval = range.Ranges.First();
            from = interval.From ?? Math.Max(0, length - interval.To.GetValueOrDefault());
            to = interval.From.HasValue ? Math.Min(length - 1, interval.To ?? long.MaxValue) : length - 1;
            return true;
        }
        private async Task HeadAsync(HttpContext context, RequestPaths paths) {
            if (!CanRead) {
                await WriteMethodNotAllowedAsync(context);
                return;
            }
            var entry = await mFilesystem.GetEntryAsync(paths.ProviderPath, context.RequestAborted);
            if (entry == null) {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.ContentType = GetContentType(entry);
            context.Response.ContentLength = entry.Length;
        }
        private async Task OptionsAsync(HttpContext context, RequestPaths paths) {
            if (!await mFilesystem.ExistsAsync(paths.ProviderPath, context.RequestAborted)) {
                await WriteStatusAsync(context, StatusCodes.Status404NotFound);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            context.Response.Headers.Allow = GetAllowedMethods();
        }
        private async Task PutAsync(HttpContext context, RequestPaths paths) {
            if (!CanWrite) {
                await WriteMethodNotAllowedAsync(context);
                return;
            }

            // preserve vendor dispatch and accept raw uploads even without Content-Type
            var entry = await mFilesystem.GetEntryAsync(paths.ProviderPath, context.RequestAborted);
            context.Response.StatusCode = entry == null ? StatusCodes.Status201Created : StatusCodes.Status200OK;
            string contentType = context.Request.ContentType ?? "";
            if (contentType.StartsWith(FilesystemHttp.MIMETYPE_FS_COPY, StringComparison.Ordinal)) {
                await CopyAsync(context, paths);
            } else if (contentType.StartsWith(FilesystemHttp.MIMETYPE_FS_MOVE, StringComparison.Ordinal)) {
                await MoveAsync(context, paths);
            } else if (contentType.StartsWith(FilesystemHttp.MIMETYPE_FS_SYNC, StringComparison.Ordinal)) {
                await SyncAsync(context, paths);
            } else if (contentType.StartsWith(FilesystemHttp.MIMETYPE_FS_ENTRY_DIRECTORY, StringComparison.Ordinal)) {
                entry ??= await mFilesystem.CreateDirectoryAsync(paths.ProviderPath, context.RequestAborted);
                await WriteEntryAsync(context, entry);
            } else {
                bool append = contentType.StartsWith(FilesystemHttp.MIMETYPE_FS_APPEND, StringComparison.Ordinal);
                await SaveFileAsync(context, paths.ProviderPath, append);
            }
        }
        private async Task SaveFileAsync(HttpContext context, string path, bool append) {
            var settings = new SaveFileSettings { Append = append };
            var entry = await mFilesystem.SaveFileAsync(path, context.Request.Body, settings, context.RequestAborted);
            await WriteEntryAsync(context, entry);
        }
        private async Task CopyAsync(HttpContext context, RequestPaths paths) {
            var request = await ReadJsonAsync<FilesystemHttp.CopyRequest>(context);
            string? source = await FindSourceAsync(context, request == null ? null : BuildHttpPath(request.Source, paths.Mount));
            if (request != null && source != null) {
                var settings = new CopySettings {
                    IgnoreErrors = request.IgnoreErrors, Overwrite = request.Overwrite, Recursive = request.Recursive, Tries = request.Tries
                };
                await mFilesystem.CopyAsync(source, paths.ProviderPath, settings, GetLogger(context), context.RequestAborted);
            }
        }
        private async Task MoveAsync(HttpContext context, RequestPaths paths) {
            var request = await ReadJsonAsync<FilesystemHttp.MoveRequest>(context);
            string? source = await FindSourceAsync(context, request == null ? null : BuildHttpPath(request.Source, paths.Mount));
            if (request != null && source != null) {
                var settings = new MoveSettings { IgnoreErrors = request.IgnoreErrors };
                await mFilesystem.MoveAsync(source, paths.ProviderPath, settings, GetLogger(context), context.RequestAborted);
            }
        }
        private async Task SyncAsync(HttpContext context, RequestPaths paths) {
            var request = await ReadJsonAsync<FilesystemHttp.SyncRequest>(context);
            string? source = await FindSourceAsync(context, request == null ? null : BuildHttpPath(request.Source, paths.Mount));
            if (request != null && source != null) {
                var settings = new SyncSettings {
                    DestinationExcludes = request.DestinationExcludes, SourceExcludes = request.SourceExcludes, IgnoreErrors = request.IgnoreErrors,
                    Mode = request.Mode, Tries = request.Tries
                };
                await mFilesystem.SyncAsync(source, paths.ProviderPath, settings, GetLogger(context), context.RequestAborted);
            }
        }
        private async Task<string?> FindSourceAsync(HttpContext context, string? path) {
            if (path == null || !await mFilesystem.ExistsAsync(path, context.RequestAborted)) {
                await WriteStatusAsync(context, StatusCodes.Status404NotFound);
                return null;
            }
            return path;
        }
        private async Task DeleteAsync(HttpContext context, RequestPaths paths) {
            if (!CanWrite) {
                await WriteMethodNotAllowedAsync(context);
                return;
            }
            var token = context.RequestAborted;
            string path = paths.ProviderPath;
            if (!await mFilesystem.ExistsAsync(path, token)) {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            switch (context.Request.Headers[FilesystemHttp.HEADER_FS_IF_ENTRY_FILE].ToString()) {
                case "file":
                    await mFilesystem.DeleteFileAsync(path, token);
                    break;
                case "dir":
                    await mFilesystem.DeleteDirectoryAsync(path, token);
                    break;
                default:
                    await mFilesystem.DeleteAsync(path, token);
                    break;
            }
        }
        private async Task PatchAsync(HttpContext context, RequestPaths paths) {
            if (!CanWrite) {
                await WriteMethodNotAllowedAsync(context);
                return;
            }
            var patch = await ReadJsonAsync<FilesystemHttp.PatchRequest>(context);
            string path = paths.ProviderPath;
            var token = context.RequestAborted;
            if (!await mFilesystem.ExistsAsync(path, token)) {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            } else if (patch == null) {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
            } else if (patch.Metadata != null) {
                await mFilesystem.SetMetadataAsync(path, patch.Metadata, token);
            } else if (patch.Modified.HasValue) {
                await mFilesystem.TouchAsync(path, patch.Modified.Value, token);
            }
        }
        private static async Task<T?> ReadJsonAsync<T>(HttpContext context) where T : class {
            if (!context.Request.HasJsonContentType()) {
                throw new BadHttpRequestException("Expected a JSON request body.", StatusCodes.Status415UnsupportedMediaType);
            }
            try {
                return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted);
            } catch (JsonException) {
                throw new BadHttpRequestException("Invalid JSON request body.", StatusCodes.Status400BadRequest);
            }
        }
        private Task WriteEntryAsync(HttpContext context, Entry entry) {
            string json = entry.ToJson(UnbuildPath(entry.Path));
            context.Response.ContentType = FilesystemHttp.MIMETYPE_FS_ENTRY;
            return context.Response.WriteAsync(json, context.RequestAborted);
        }
        private Task WriteMethodNotAllowedAsync(HttpContext context) {
            context.Response.Headers.Allow = GetAllowedMethods();
            return WriteStatusAsync(context, StatusCodes.Status405MethodNotAllowed);
        }
        private string GetAllowedMethods() {
            const string writes = ",PUT,DELETE,PATCH";
            return "OPTIONS" + (CanRead ? ",GET,HEAD" : "") + (CanWrite ? writes : "");
        }
        private static string GetContentType(Entry entry) {
            string type = MimeTypeUtils.GetMimeType(entry.Name);
            return MimeTypeUtils.IsText(type) ? type + "; charset=utf-8" : type;
        }
        private static ILogger<IFilesystem> GetLogger(HttpContext context) {
            return context.RequestServices.GetRequiredService<ILogger<IFilesystem>>();
        }
        private static Task WriteStatusAsync(HttpContext context, int statusCode) {
            context.Response.StatusCode = statusCode;
            return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask :
                context.Response.WriteAsync(HttpUtils.GetHttpCodeDescription(statusCode), context.RequestAborted);
        }
        private static Task WriteErrorAsync(HttpContext context, int statusCode) {
            // a partially streamed body cannot be replaced with an error response
            var response = context.Response;
            if (response.HasStarted || context.RequestAborted.IsCancellationRequested) {
                context.Abort();
                return Task.CompletedTask;
            }
            response.ContentType = null;
            response.ContentLength = null;
            response.Headers.Remove(HeaderNames.ContentRange);
            return WriteStatusAsync(context, statusCode);
        }
        private RequestPaths ResolvePaths(HttpContext context, string? filesystemPath) {
            // a route group leaves Request.Path intact; use the matched catch-all to find the group boundary
            var request = context.Request;
            string path = request.Path.Value ?? "";
            int mountLength = Math.Max(0, path.Length - (filesystemPath?.Length ?? 0));
            if (mountLength > 0 && path[mountLength - 1] == '/') {
                mountLength--;
            }
            string relativePath = path[mountLength..];
            var group = new PathString(path[..mountLength]);
            var pathBase = new PathString(request.PathBase.Value?.TrimEnd('/'));
            var mount = pathBase.Add(group);
            string mountUri = EscapePath(mount.Value ?? "");

            // preserve the wire spelling of escaped mount segments for clients that rebase by prefix length
            string? target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (mount.HasValue && target != null && target.StartsWith("/", StringComparison.Ordinal)) {
                int queryStart = target.IndexOf('?');
                string rawPath = queryStart < 0 ? target : target[..queryStart];
                // a stripped target may start with the same segments as the complete mount
                if (TryGetRawMount(rawPath, mount, out string rawMount) &&
                    (!pathBase.HasValue || PathString.FromUriComponent(rawPath) != request.Path)) {
                    mountUri = rawMount;
                } else if (group.HasValue && TryGetRawMount(rawPath, group, out string rawGroup)) {
                    // a proxy may set PathBase to a prefix it already removed from the request target
                    mountUri = EscapePath(pathBase.Value ?? "") + rawGroup;
                }
            }
            return new RequestPaths(BuildPath(relativePath), relativePath, mount, mountUri);
        }
        private string BuildPath(string path) {
            // check both forms for traversal while leaving literal percent escapes in the provider path
            string requestPath = path.Length == 0 ? "/" : path;
            try {
                PathUtils.NormalizeStrict(DecodePath(requestPath));
                string providerPath = PathUtils.Combine(mFilesystemPath, PathUtils.NormalizeStrict(requestPath));
                if (PathUtils.IsWithin(providerPath, mFilesystemPath)) {
                    return providerPath;
                }
            } catch (ArgumentException) {
                throw new BadHttpRequestException("Invalid filesystem request path.", StatusCodes.Status400BadRequest);
            }
            throw new BadHttpRequestException("Path is outside the filesystem root.", StatusCodes.Status400BadRequest);
        }
        private string UnbuildPath(string path) {
            string providerPath = PathUtils.NormalizeStrict(path);
            if (!PathUtils.IsWithin(providerPath, mFilesystemPath)) {
                throw new InvalidOperationException("The filesystem returned a path outside the configured root.");
            }
            return PathUtils.Uncombine(mFilesystemPath, providerPath, StringComparison.Ordinal);
        }
        private string BuildHttpPath(string? path, PathString mount) {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("/", StringComparison.Ordinal)) {
                throw new BadHttpRequestException("The source path must be an absolute HTTP path.", StatusCodes.Status400BadRequest);
            }
            // decode the mount only; source DTOs contain literal filesystem paths after it
            int prefixEnd = GetPrefixEnd(path, mount);
            if (PathString.FromUriComponent(path[..prefixEnd]) != mount) {
                throw new BadHttpRequestException("The source path is outside the HTTP mount.", StatusCodes.Status400BadRequest);
            }
            return BuildPath(path[prefixEnd..]);
        }
        private static int GetPrefixEnd(string path, PathString mount) {
            int end = 0;
            foreach (char character in mount.Value ?? "") {
                if (character == '/') {
                    end = path.IndexOf('/', end + 1);
                    if (end < 0) {
                        return path.Length;
                    }
                }
            }
            return end;
        }
        private static bool TryGetRawMount(string path, PathString mount, out string rawMount) {
            rawMount = path[..GetPrefixEnd(path, mount)];
            return PathString.FromUriComponent(rawMount) == mount;
        }
        private static string EscapePath(string path) {
            return new PathString(path.Replace("%", "%25", StringComparison.Ordinal)).ToUriComponent();
        }
        private static string DecodePath(string path) {
            // bound the work required to validate nested encoding
            for (int i = 0; i < 4; i++) {
                string unescaped = Uri.UnescapeDataString(path);
                if (unescaped == path) {
                    return path;
                }
                path = unescaped;
            }
            if (Uri.UnescapeDataString(path) != path) {
                throw new BadHttpRequestException("Excessive path encoding.", StatusCodes.Status400BadRequest);
            }
            return path;
        }

        private readonly record struct RequestPaths(string ProviderPath, string RelativePath, PathString Mount, string MountUri);
    }
}
