using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Models;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit.Abstractions;

namespace Eva.Tests;

/// <summary>
/// OPT-IN real smoke for the local chat+vision LLM (Gemma 4 E4B-it via ModelManager):
/// NOT part of the default run (§13: CI stays hermetic, no models). Set
/// <c>EVA_GEMMA_SMOKE=1</c> plus (optionally)
/// <c>EVA_GEMMA_SMOKE_LLAMA_SERVER</c> (llama-server binary; default: PATH/seed),
/// <c>EVA_GEMMA_SMOKE_MODELS_ROOT</c> (default: platform data dir /Eva/models),
/// <c>EVA_GEMMA_SMOKE_NGL</c> (<c>0</c> default CPU-only, <c>auto</c> = --fit, or int),
/// <c>EVA_GEMMA_SMOKE_FIXTURE</c> (optional screenshot for an OCR/title question).
/// Materializes (if needed), spawns, streams a German text answer, asks a counting
/// question about a synthetic 3-blue-squares image (vision content parts) and stops the
/// server gracefully. Proves the provider path end-to-end without the app host.
/// </summary>
public sealed class GemmaRealSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealGemma_LocalModel_TextAndVision()
    {
        if (Environment.GetEnvironmentVariable("EVA_GEMMA_SMOKE") != "1")
            return; // opt-in — absent in default runs

        var modelsRoot = Environment.GetEnvironmentVariable("EVA_GEMMA_SMOKE_MODELS_ROOT")
                         ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                             "Eva", "models");
        var llamaServer = Environment.GetEnvironmentVariable("EVA_GEMMA_SMOKE_LLAMA_SERVER")
                          ?? LlamaServerPathResolver.Resolve(null, seedDir: null);
        if (string.IsNullOrWhiteSpace(llamaServer))
            throw new InvalidOperationException("Set EVA_GEMMA_SMOKE_LLAMA_SERVER to the llama-server binary");

        var nglRaw = Environment.GetEnvironmentVariable("EVA_GEMMA_SMOKE_NGL") ?? "0";
        var ngl = nglRaw.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? -1
            : int.Parse(nglRaw, CultureInfo.InvariantCulture);

        var manager = new ModelManager(new ModelManagerOptions
        {
            LlamaServerPath = llamaServer,
            Ngl = ngl,
            HealthTimeout = TimeSpan.FromSeconds(300),
        }, modelsRoot, NullLogger<ModelManager>.Instance);
        var provider = new LocalModelLlmProvider(
            manager,
            new LocalModelLlmOptions
            {
                ModelId = ModelCatalog.Gemma4E4BItId,
                Temperature = 0,
                MaxTokens = 256,
                Timeout = TimeSpan.FromMinutes(5),
            });

        try
        {
            // 1) German text turn (streaming).
            var sw = Stopwatch.StartNew();
            var text = await StreamAsync(provider, [
                new LlmMessage("system", "Antworte auf Deutsch in genau einem kurzen Satz."),
                new LlmMessage("user", "Was ist die Hauptstadt von Frankreich?"),
            ]);
            sw.Stop();
            output.WriteLine($"text ({sw.ElapsedMilliseconds} ms): {text}");
            Assert.Contains("Paris", text, StringComparison.OrdinalIgnoreCase);

            // 2) Synthetic image with exactly 3 blue squares (vision content parts).
            var png = MakeThreeBlueSquaresPng();
            sw.Restart();
            var answer = await StreamAsync(provider, [
                new LlmMessage("user", "How many blue squares are in this image? Answer with the number only."),
            ], [new LlmAttachment("image", ImageBytes: png, MimeType: "image/png")]);
            sw.Stop();
            output.WriteLine($"vision count ({sw.ElapsedMilliseconds} ms): {answer}");
            Assert.Contains("3", answer);

            // 3) Optional OCR-ish question about a real screenshot fixture.
            var fixture = Environment.GetEnvironmentVariable("EVA_GEMMA_SMOKE_FIXTURE");
            if (!string.IsNullOrWhiteSpace(fixture) && File.Exists(fixture))
            {
                sw.Restart();
                var title = await StreamAsync(provider, [
                    new LlmMessage("user", "What web page is shown in this screenshot? Answer in one short line."),
                ], [new LlmAttachment("image", ImageBytes: await File.ReadAllBytesAsync(fixture), MimeType: "image/png")]);
                sw.Stop();
                output.WriteLine($"fixture ({sw.ElapsedMilliseconds} ms): {title}");
                Assert.False(string.IsNullOrWhiteSpace(title));
            }

            Assert.True(manager.IsServerRunning(ModelCatalog.Gemma4E4BItId));
            output.WriteLine($"endpoint: {manager.GetServer(ModelCatalog.Gemma4E4BItId).Endpoint?.BaseUrl} " +
                             $"(ngl={nglRaw})");
        }
        finally
        {
            await manager.DisposeAsync(); // graceful stop — no orphan llama-server
        }
    }

    private static async Task<string> StreamAsync(
        ILlmProvider provider, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmAttachment>? attachments = null)
    {
        var sb = new System.Text.StringBuilder();
        await foreach (var chunk in provider.StreamAsync(
            new LlmRequest(messages, Attachments: attachments)))
        {
            if (chunk.Text is not null)
                sb.Append(chunk.Text);
        }
        return sb.ToString();
    }

    private static byte[] MakeThreeBlueSquaresPng()
    {
        using var bitmap = new SKBitmap(240, 120);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = new SKColor(0, 0, 255) };
            canvas.DrawRect(20, 30, 40, 40, paint);
            canvas.DrawRect(100, 30, 40, 40, paint);
            canvas.DrawRect(180, 30, 40, 40, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
