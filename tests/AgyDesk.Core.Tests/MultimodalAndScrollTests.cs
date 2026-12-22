using System.Text.Json;
using AgyDesk.Core.Agent;
using AgyDesk.Core.Agy;
using AgyDesk.Core.Models;
using AgyDesk.Core.Providers;
using AgyDesk.Core.Storage;
using Xunit;

namespace AgyDesk.Core.Tests;

public sealed class MultimodalAndScrollTests : IDisposable
{
    private readonly string _tempDir;

    public MultimodalAndScrollTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"agydesk-mm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static readonly byte[] TinyPngBytes =
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public void ImageAttachmentHelper_SavesPortableRelativePathAndLoadsBase64()
    {
        var att = ImageAttachmentHelper.SaveImageBytes(_tempDir, TinyPngBytes, "image/png", "Screenshot.png", 1, 1);

        Assert.Equal(AttachmentKind.Image, att.Kind);
        Assert.True(att.IsImage);
        Assert.StartsWith("attachments/", att.Path);
        Assert.Equal("image/png", att.MimeType);
        Assert.Equal(1, att.ImageWidth);
        Assert.Equal(1, att.ImageHeight);
        Assert.Equal(TinyPngBytes.Length, att.FileSizeBytes);

        var loaded = ImageAttachmentHelper.TryLoadImageContent(att, _tempDir);
        Assert.NotNull(loaded);
        Assert.Equal("image/png", loaded.MimeType);
        Assert.Equal(Convert.ToBase64String(TinyPngBytes), loaded.Base64Data);
    }

    [Fact]
    public void ImageAttachmentHelper_ResolvesMovedPortableFolder()
    {
        var att = ImageAttachmentHelper.SaveImageBytes(_tempDir, TinyPngBytes, "image/png", "moved.png", 1, 1);
        var originalFile = ImageAttachmentHelper.ResolveAttachmentPath(att.Path, _tempDir);
        var fileName = Path.GetFileName(originalFile);

        var movedDataDir = Path.Combine(_tempDir, "moved-data");
        Directory.CreateDirectory(Path.Combine(movedDataDir, "attachments"));
        File.Copy(originalFile, Path.Combine(movedDataDir, "attachments", fileName));

        // Simulasikan path absolut lama yang sudah tidak ada
        var stalePath = Path.Combine("Z:", "OldPortableDir", "data", "attachments", fileName);
        var resolved = ImageAttachmentHelper.ResolveAttachmentPath(stalePath, movedDataDir);

        Assert.True(File.Exists(resolved));
        Assert.Equal(Path.Combine(movedDataDir, "attachments", fileName), resolved);
    }

    [Fact]
    public void ImageAttachmentHelper_ImportRejectsUnsupportedExtensionAndOversizedBytes()
    {
        var txtPath = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(txtPath, "hello");
        Assert.Throws<NotSupportedException>(() => ImageAttachmentHelper.ImportImageFile(_tempDir, txtPath));

        var tooLarge = new byte[ImageAttachmentHelper.MaxImageBytes + 1];
        Assert.Throws<InvalidOperationException>(() => ImageAttachmentHelper.SaveImageBytes(_tempDir, tooLarge));
    }

    [Fact]
    public void AgyAcpClient_BuildAcpPromptBlocks_RespectsImageCapability()
    {
        var att = ImageAttachmentHelper.SaveImageBytes(_tempDir, TinyPngBytes, "image/png", "bug.png", 1, 1);
        var history = new List<ChatMessage>
        {
            new()
            {
                Role = "user",
                Content = "Check this bug",
                Attachments = [att]
            }
        };

        var blocksWithImage = AgyAcpClient.BuildAcpPromptBlocks(history, isChatOnly: false, _tempDir, supportsImagePrompt: true);
        Assert.Equal(2, blocksWithImage.Count);
        Assert.Equal("text", blocksWithImage[0]?["type"]?.GetValue<string>());
        Assert.Equal("image", blocksWithImage[1]?["type"]?.GetValue<string>());
        Assert.Equal("image/png", blocksWithImage[1]?["mimeType"]?.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(TinyPngBytes), blocksWithImage[1]?["data"]?.GetValue<string>());

        var blocksWithoutImage = AgyAcpClient.BuildAcpPromptBlocks(history, isChatOnly: false, _tempDir, supportsImagePrompt: false);
        Assert.Single(blocksWithoutImage);
        Assert.Contains("bug.png", blocksWithoutImage[0]?["text"]?.GetValue<string>());

        using var docTrue = JsonDocument.Parse("{\"agentCapabilities\":{\"promptCapabilities\":{\"image\":true}}}");
        using var docFalse = JsonDocument.Parse("{\"agentCapabilities\":{\"promptCapabilities\":{\"image\":false}}}");
        Assert.True(AgyAcpClient.ParseSupportsImagePrompt(docTrue.RootElement));
        Assert.False(AgyAcpClient.ParseSupportsImagePrompt(docFalse.RootElement));
    }

    [Fact]
    public void ChatScrollVisibilityHelper_UpdateAutoScrollPin_HandlesStreamingAndManualScroll()
    {
        // Pertumbuhan tinggi konten saat streaming tidak boleh melepas pin dan bukan scroll manual
        var streaming = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            currentlyPinned: true,
            offsetY: 400,
            extentHeight: 1200,
            viewportHeight: 600,
            offsetDeltaY: 0,
            extentDeltaY: 120,
            viewportDeltaY: 0);
        Assert.True(streaming.IsPinned);
        Assert.False(streaming.IsManualUserScroll);

        // User scroll manual ke atas menjauh dari bawah -> unpin
        var scrollUp = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            currentlyPinned: true,
            offsetY: 300,
            extentHeight: 1200,
            viewportHeight: 600,
            offsetDeltaY: -80,
            extentDeltaY: 0,
            viewportDeltaY: 0);
        Assert.False(scrollUp.IsPinned);
        Assert.True(scrollUp.IsManualUserScroll);

        // User scroll manual kembali dekat bawah -> re-pin
        var scrollDown = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            currentlyPinned: false,
            offsetY: 590,
            extentHeight: 1200,
            viewportHeight: 600,
            offsetDeltaY: 90,
            extentDeltaY: 0,
            viewportDeltaY: 0);
        Assert.True(scrollDown.IsPinned);
        Assert.True(scrollDown.IsManualUserScroll);

        // Resize viewport bukan scroll manual
        var resize = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            currentlyPinned: true,
            offsetY: 400,
            extentHeight: 1200,
            viewportHeight: 650,
            offsetDeltaY: -10,
            extentDeltaY: 0,
            viewportDeltaY: 50);
        Assert.True(resize.IsPinned);
        Assert.False(resize.IsManualUserScroll);

        // Lompatan offset ke atas akibat reflow / FinishStreaming tanpa input user TIDAK boleh melepas pin
        var layoutJumpWithoutUser = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            currentlyPinned: true,
            offsetY: 100,
            extentHeight: 1500,
            viewportHeight: 600,
            offsetDeltaY: -700,
            extentDeltaY: 0,
            viewportDeltaY: 0,
            hasUserScrollInput: false);
        Assert.True(layoutJumpWithoutUser.IsPinned);
        Assert.False(layoutJumpWithoutUser.IsManualUserScroll);

        // Scroll manual user ke atas saat streaming tumbuh pada frame yang sama HARUS langsung melepas pin
        var manualScrollDuringStreaming = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            currentlyPinned: true,
            offsetY: 520,
            extentHeight: 1400,
            viewportHeight: 600,
            offsetDeltaY: -80,
            extentDeltaY: 120,
            viewportDeltaY: 0,
            hasUserScrollInput: true);
        Assert.False(manualScrollDuringStreaming.IsPinned);
        Assert.True(manualScrollDuringStreaming.IsManualUserScroll);
    }

    [Fact]
    public void ChatMessageWindowHelper_ComputesWindowPrependTrimAndAnchorCorrectly()
    {
        // Initial window pada sesi panjang (100 pesan -> mulai dari indeks 70 untuk 30 pesan terakhir)
        Assert.Equal(0, ChatMessageWindowHelper.ComputeInitialWindowStart(12, initialWindowSize: 30));
        Assert.Equal(70, ChatMessageWindowHelper.ComputeInitialWindowStart(100, initialWindowSize: 30));

        // Reverse infinite scroll batching sampai indeks 0
        var firstBatch = ChatMessageWindowHelper.ComputePrependRange(currentStartIndex: 70, batchSize: 20);
        Assert.Equal((50, 20), firstBatch);
        var lastPartialBatch = ChatMessageWindowHelper.ComputePrependRange(currentStartIndex: 12, batchSize: 20);
        Assert.Equal((0, 12), lastPartialBatch);
        Assert.Equal((0, 0), ChatMessageWindowHelper.ComputePrependRange(currentStartIndex: 0, batchSize: 20));

        // Sliding window trim: hanya potong saat pinned, tidak generating, dan tidak sedang loading
        Assert.Equal(0, ChatMessageWindowHelper.ComputeTrimCount(60, isAutoScrollPinned: false, isGenerating: false, isLoadingEarlier: false));
        Assert.Equal(0, ChatMessageWindowHelper.ComputeTrimCount(60, isAutoScrollPinned: true, isGenerating: true, isLoadingEarlier: false));
        Assert.Equal(0, ChatMessageWindowHelper.ComputeTrimCount(60, isAutoScrollPinned: true, isGenerating: false, isLoadingEarlier: true));
        Assert.Equal(0, ChatMessageWindowHelper.ComputeTrimCount(45, isAutoScrollPinned: true, isGenerating: false, isLoadingEarlier: false));
        Assert.Equal(16, ChatMessageWindowHelper.ComputeTrimCount(46, isAutoScrollPinned: true, isGenerating: false, isLoadingEarlier: false));
        Assert.Equal(10, ChatMessageWindowHelper.ComputeTrimCount(40, isAutoScrollPinned: true, isGenerating: false, isLoadingEarlier: false, forceToTarget: true));

        // Scroll anchoring: pertahankan posisi baca setelah konten baru disisipkan di atas
        var anchored = ChatMessageWindowHelper.ComputeAnchoredOffsetY(
            previousOffsetY: 35,
            previousExtentHeight: 2000,
            newExtentHeight: 3400,
            viewportHeight: 700);
        Assert.Equal(1435, anchored);

        // Trigger load hanya saat scroll manual ke atas di dekat tepi atas
        Assert.True(ChatMessageWindowHelper.ShouldTriggerLoadEarlier(
            offsetY: 40,
            offsetDeltaY: -25,
            hasEarlierMessages: true,
            isLoadingEarlier: false,
            isManualUserScroll: true));
        Assert.False(ChatMessageWindowHelper.ShouldTriggerLoadEarlier(
            offsetY: 40,
            offsetDeltaY: 25,
            hasEarlierMessages: true,
            isLoadingEarlier: false,
            isManualUserScroll: true));
        Assert.False(ChatMessageWindowHelper.ShouldTriggerLoadEarlier(
            offsetY: 40,
            offsetDeltaY: -25,
            hasEarlierMessages: true,
            isLoadingEarlier: false,
            isManualUserScroll: false));
    }
}
