using System.Net;
using System.Text;
using DProjects.Factories;
using DProjects.Fs.Test;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DProjects.Fs.Http.Test {

    public class FilesystemHttpEndpointContractTests : FilesystemTests {

        // consts
        private const string MOUNT = "/gateway/shares/team%20files%21";

        // vars
        private readonly WebApplication mApp;

        // ctor
        public FilesystemHttpEndpointContractTests() : base("mem:") {
            // let the unmodified HTTP client use a real server on an isolated loopback port
            mApp = CreateApp();
            try {
                mApp.StartAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
                string url = mApp.Urls.Single() + MOUNT;
                using var root = mFilesystemFactoryByUrl.Create(url);
                root.CreateDirectory("/share");
                mFilesystem.Dispose();
                mFilesystem = mFilesystemFactoryByUrl.Create(url + "/share");
            } catch {
                mApp.DisposeAsync().AsTask().GetAwaiter().GetResult();
                mFilesystem.Dispose();
                throw;
            }
        }

        // methods
        [Fact]
        public async Task ClientKeepsEscapedMountAndLiteralPercentNamesAcrossTransfers() {
            // operate relative to a client subdirectory beneath the escaped mount
            var token = TestContext.Current.CancellationToken;
            const string name = "/literal%20name.txt";
            using var content = new MemoryStream(Encoding.UTF8.GetBytes("chunked content"));
            using var chunked = mFilesystemFactoryByUrl.Create(mApp.Urls.Single() + MOUNT + "/share?maxFileUploadSize=8");
            Assert.Equal(name, (await chunked.SaveFileAsync(name, content, new(), token)).Path);
            await mFilesystem.CreateDirectoryAsync("/source", token);
            await mFilesystem.CreateDirectoryAsync("/destination", token);

            // send complete public source paths through all three operations
            await mFilesystem.CopyAsync(name, "/copy.txt", new(), mLogger, token);
            await mFilesystem.MoveAsync("/copy.txt", "/source/moved.txt", new(), mLogger, token);
            await mFilesystem.SyncAsync("/source", "/destination", new() { Mode = SyncModes.LeftToRight }, mLogger, token);
            Assert.False(await mFilesystem.ExistsAsync("/copy.txt", token));
            Assert.Equal(name, (await mFilesystem.GetEntryAsync(name, token))?.Path);
            await using var result = await mFilesystem.LoadReadStreamAsync("/destination/moved.txt", new(), token);
            using var reader = new StreamReader(result);
            Assert.Equal("chunked content", await reader.ReadToEndAsync(token));
        }
        public override void Dispose() {
            base.Dispose();
            mApp.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // methods (private)
        private static WebApplication CreateApp() {
            // expose a non-root provider path under a path base and nested route groups
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Services.AddSingleton<IFactoryByUrl<IFilesystem>>(new FilesystemMemFactory());
            builder.Services.AddSingleton(new FilesystemHttpEndpoint.Options("/public", "mem:") {
                AllowAnonymous = true,
                Mode = FilesystemHttpEndpoint.Modes.ReadWrite
            });
            builder.Services.AddSingleton<FilesystemHttpEndpoint>();
            var app = builder.Build();
            app.UsePathBase(new PathString("/gateway"));
            app.UseRouting();
            app.Services.GetRequiredService<FilesystemHttpEndpoint>().Map(app.MapGroup("/shares").MapGroup("/team files!"));

            return app;
        }
    }
}
