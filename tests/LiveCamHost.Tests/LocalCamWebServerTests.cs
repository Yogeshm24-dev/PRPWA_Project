using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LiveCamHost.Services;

namespace LiveCamHost.Tests;

public sealed class LocalCamWebServerTests
{
    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task ServesWebpageRedirectsSlugAndEnforcesPinAuth()
    {
        string tempWww = Path.Combine(Path.GetTempPath(), "LiveCamWwwTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempWww);
        await File.WriteAllTextAsync(Path.Combine(tempWww, "index.html"), "<html><body>LiveCam Test</body></html>");
        await File.WriteAllTextAsync(Path.Combine(tempWww, "app.js"), "console.log('ok');");

        int port = GetFreeTcpPort();
        await using var server = new LocalCamWebServer(tempWww);
        server.Config.RouteSlug = "studio";
        server.Config.PinProtected = true;
        server.Config.PinCode = "2468";
        await server.StartAsync(port);

        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}")
            };

            // Root redirects to configured slug
            using HttpResponseMessage rootResp = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.Redirect, rootResp.StatusCode);
            Assert.Equal("/studio", rootResp.Headers.Location?.ToString());

            // Webpage loads cleanly
            string html = await client.GetStringAsync("/studio");
            Assert.Contains("LiveCam Test", html);

            // Frame endpoint requires PIN when PinProtected = true
            byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];
            server.UpdateLiveFrame(fakeJpeg, 640, 480);

            using HttpResponseMessage unauthFrame = await client.GetAsync("/api/frame.jpg");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthFrame.StatusCode);

            // Wrong PIN rejected
            using var badPinContent = new StringContent("""{"pin":"9999"}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage badPinResp = await client.PostAsync("/api/verify", badPinContent);
            Assert.Equal(HttpStatusCode.Unauthorized, badPinResp.StatusCode);

            // Correct PIN issues token
            using var okPinContent = new StringContent("""{"pin":"2468"}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage okPinResp = await client.PostAsync("/api/verify", okPinContent);
            Assert.Equal(HttpStatusCode.OK, okPinResp.StatusCode);
            using JsonDocument verifyJson = JsonDocument.Parse(await okPinResp.Content.ReadAsStringAsync());
            string token = verifyJson.RootElement.GetProperty("token").GetString()!;
            Assert.False(string.IsNullOrEmpty(token));

            // Authorized frame succeeds and returns exact JPEG bytes
            using var frameReq = new HttpRequestMessage(HttpMethod.Get, "/api/frame.jpg");
            frameReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage frameResp = await client.SendAsync(frameReq);
            Assert.Equal(HttpStatusCode.OK, frameResp.StatusCode);
            Assert.Equal("image/jpeg", frameResp.Content.Headers.ContentType?.MediaType);
            byte[] returnedBytes = await frameResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(fakeJpeg, returnedBytes);

            // Pausing stream blocks frames with 503
            server.SetStreamActive(false);
            using var pausedReq = new HttpRequestMessage(HttpMethod.Get, "/api/frame.jpg");
            pausedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage pausedResp = await client.SendAsync(pausedReq);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, pausedResp.StatusCode);
        }
        finally
        {
            await server.StopAsync();
            try { Directory.Delete(tempWww, recursive: true); } catch { }
        }
    }
}
