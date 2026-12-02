using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using System.Collections.Generic;

using DProjects.Fs.Test;
using DProjects.Fs.Http;
using DProjects.Utils;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using DProjects.Factories;
using System.Runtime.CompilerServices;

namespace DProjects.Fs.Http.Test {

    [Trait("Category", "Integration")]
    public class FilesystemHttpTests : FilesystemTests {

        //vars
        private IHost mHost;

        //ctor
        public FilesystemHttpTests() : base("http://127.0.0.1:82/") {
            var host = new HostBuilder().ConfigureWebHost(webBuilder => {
                webBuilder.UseKestrel(options => {
                    options.ListenLocalhost(82);
                    options.AllowSynchronousIO = true;
                });
                webBuilder.ConfigureServices(services => {
                    services.AddAuthorization();
                    services.AddSingleton<IFactoryByUrl<IFilesystem>>(services => {
                        return new DProjects.Fs.FilesystemMemFactory();
                    });
                });
                webBuilder.Configure(app => {
                    var options = new FilesystemHttpMiddleware.Options("/", "mem:") { 
                        AllowAnonymous = true,
                        Mode = FilesystemHttpMiddleware.Modes.ReadWrite
                    };
                    // expose an additional filesystem under a nested mount for client compatibility tests
                    app.Map("/gateway", gateway => gateway.Map(new PathString("/shares/team files!"),
                        branch => branch.UseMiddleware<FilesystemHttpMiddleware>(options)));
                    app.UseMiddleware<FilesystemHttpMiddleware>(options);
                });
            });
            mHost = host.Start();
        }
        //methods
        [Fact]
        public async Task ClientOperationsKeepPublicMountAndLiteralPercentEncodedNames() {
            // use the actual HTTP client against the nested, escaped mount
            var url = new Uri("http://127.0.0.1:82/gateway/shares/team%20files%21");
            using var client = new FilesystemHttp(url, 1024, FilesystemHttp.AuthSchemes.None, false);
            var cancellationToken = TestContext.Current.CancellationToken;
            var logger = NullLogger<IFilesystem>.Instance;
            using var content = new MemoryStream([42]);
            await client.SaveFileAsync("/literal%20name.txt", content, new(), cancellationToken);
            await client.CreateDirectoryAsync("/source", cancellationToken);
            await client.CreateDirectoryAsync("/destination", cancellationToken);

            // exercise complete public source paths through all three operations
            await client.CopyAsync("/literal%20name.txt", "/copy.txt", new(), logger, cancellationToken);
            Assert.Equal("/copy.txt", (await client.GetEntryAsync("/copy.txt", cancellationToken))?.Path);
            await client.MoveAsync("/copy.txt", "/source/moved.txt", new(), logger, cancellationToken);
            await client.SyncAsync("/source", "/destination", new() { Mode = SyncModes.LeftToRight }, logger, cancellationToken);

            // verify the client can read the synchronized copy
            Assert.False(await client.ExistsAsync("/copy.txt", cancellationToken));
            using var result = await client.LoadReadStreamAsync("/destination/moved.txt", new(), cancellationToken);
            Assert.Equal(42, result.ReadByte());
        }
        public override void Dispose() {
            mHost.Dispose();
            base.Dispose();
        }

    }
}
