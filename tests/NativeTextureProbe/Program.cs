using System;
using System.Linq;
using System.Reflection;
using SkiaSharp;
using Vortice.DXGI;

var assembly = typeof(ClickableTransparentOverlay.Overlay).Assembly;
var type = assembly.GetType("ClickableTransparentOverlay.ImGuiRenderer")
    ?? throw new InvalidOperationException("ImGuiRenderer missing");
var renderer = Activator.CreateInstance(
    type,
    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
    binder: null,
    args: new object?[] { null, null, 800, 600, true },
    culture: null) ?? throw new InvalidOperationException("native renderer creation failed");
var inputType = assembly.GetType("ClickableTransparentOverlay.ImGuiInputHandler")
    ?? throw new InvalidOperationException("ImGuiInputHandler missing");
var input = Activator.CreateInstance(
    inputType,
    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
    binder: null,
    args: new object[] { IntPtr.Zero },
    culture: null) ?? throw new InvalidOperationException("native input handler creation failed");
var probeType = assembly.GetType("ClickableTransparentOverlay.NativeGpuProbe")
    ?? throw new InvalidOperationException("NativeGpuProbe missing");
var prepareReconnect = probeType.GetMethod("PrepareReconnect", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("NativeGpuProbe.PrepareReconnect missing");
var interactiveField = probeType.GetField("interactive", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("NativeGpuProbe.interactive missing");
var keyboardCaptureField = probeType.GetField("keyboardCapture", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("NativeGpuProbe.keyboardCapture missing");
var fontSentField = probeType.GetField("fontSent", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("NativeGpuProbe.fontSent missing");

MethodInfo Method(string name) => type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException($"{name} missing");

static SKBitmap Bitmap(int width, int height, SKColor color)
{
    var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
    bitmap.Erase(color);
    return bitmap;
}

using var image = Bitmap(2, 2, new SKColor(10, 20, 30, 40));
var handle = (IntPtr)(Method("CreateImageTexture").Invoke(renderer, new object[] { image, Format.R8G8B8A8_UNorm })
    ?? throw new InvalidOperationException("texture handle missing"));
var pending = (Array)(Method("GetPendingNativeTextures").Invoke(renderer, null)
    ?? throw new InvalidOperationException("pending textures missing"));
if (pending.Length != 1) throw new InvalidOperationException("new texture was not pending");
var item = pending.GetValue(0) ?? throw new InvalidOperationException("pending texture missing");
var itemType = item.GetType();
var pixels = (byte[])(itemType.GetProperty("Pixels")?.GetValue(item)
    ?? throw new InvalidOperationException("texture pixels missing"));
if (pixels.Length != 16 || !pixels.Take(4).SequenceEqual(new byte[] { 10, 20, 30, 40 }))
    throw new InvalidOperationException("RGBA pixels were not retained exactly");

Method("MarkNativeTextureChunkSent").Invoke(renderer, new object[] { handle, 16 });
interactiveField.SetValue(null, true);
keyboardCaptureField.SetValue(null, true);
fontSentField.SetValue(null, true);
prepareReconnect.Invoke(null, new[] { input, renderer });
if (interactiveField.GetValue(null) != null || keyboardCaptureField.GetValue(null) != null ||
    !Equals(fontSentField.GetValue(null), false))
    throw new InvalidOperationException("connection-scoped input/font state remained cached across reconnect");
pending = (Array)(Method("GetPendingNativeTextures").Invoke(renderer, null)
    ?? throw new InvalidOperationException("pending textures missing after reconnect reset"));
if (pending.Length != 1) throw new InvalidOperationException("in-flight native texture was stranded after reconnect reset");
Method("AcknowledgeNativeTexture").Invoke(renderer, new object[] { handle, false });
pending = (Array)(Method("GetPendingNativeTextures").Invoke(renderer, null)
    ?? throw new InvalidOperationException("pending textures missing"));
if (pending.Length != 1) throw new InvalidOperationException("rejected texture upload was not retried");
Method("MarkNativeTextureChunkSent").Invoke(renderer, new object[] { handle, 16 });
Method("AcknowledgeNativeTexture").Invoke(renderer, new object[] { handle, true });
pending = (Array)(Method("GetPendingNativeTextures").Invoke(renderer, null)
    ?? throw new InvalidOperationException("pending textures missing"));
if (pending.Length != 0) throw new InvalidOperationException("sent texture remained pending");
if (!(bool)(Method("RemoveImageTexture").Invoke(renderer, new object[] { handle }) ?? false))
    throw new InvalidOperationException("sent texture could not be removed");
var deletes = (long[])(Method("GetPendingNativeTextureDeletes").Invoke(renderer, null)
    ?? throw new InvalidOperationException("pending deletes missing"));
if (deletes.Length != 1 || deletes[0] != handle.ToInt64())
    throw new InvalidOperationException("removed sent texture was not queued for native deletion");
Method("MarkNativeTextureDeleteInFlight").Invoke(renderer, new object[] { deletes[0] });
Method("AcknowledgeNativeTextureDelete").Invoke(renderer, new object[] { deletes[0], false });
deletes = (long[])(Method("GetPendingNativeTextureDeletes").Invoke(renderer, null)
    ?? throw new InvalidOperationException("pending deletes missing"));
if (deletes.Length != 1) throw new InvalidOperationException("rejected texture delete was not retried");
Method("MarkNativeTextureDeleteInFlight").Invoke(renderer, new object[] { deletes[0] });
Method("AcknowledgeNativeTextureDelete").Invoke(renderer, new object[] { deletes[0], true });
deletes = (long[])(Method("GetPendingNativeTextureDeletes").Invoke(renderer, null)
    ?? throw new InvalidOperationException("pending deletes missing"));
if (deletes.Length != 0) throw new InvalidOperationException("acknowledged delete remained pending");

using (var partialImage = Bitmap(256, 257, new SKColor(5, 6, 7, 8)))
{
    var partialHandle = (IntPtr)(Method("CreateImageTexture").Invoke(renderer, new object[] { partialImage, Format.R8G8B8A8_UNorm })
        ?? throw new InvalidOperationException("partial texture handle missing"));
    Method("MarkNativeTextureChunkSent").Invoke(renderer, new object[] { partialHandle, 256 * 1024 });
    if (!(bool)(Method("RemoveImageTexture").Invoke(renderer, new object[] { partialHandle }) ?? false))
        throw new InvalidOperationException("partial texture could not be removed");
    deletes = (long[])(Method("GetPendingNativeTextureDeletes").Invoke(renderer, null)
        ?? throw new InvalidOperationException("pending deletes missing"));
    if (!deletes.Contains(partialHandle.ToInt64()))
        throw new InvalidOperationException("partial native upload was not queued for cleanup");
    Method("MarkNativeTextureDeleteInFlight").Invoke(renderer, new object[] { partialHandle.ToInt64() });
    Method("AcknowledgeNativeTextureDelete").Invoke(renderer, new object[] { partialHandle.ToInt64(), true });
}

var handles = new System.Collections.Generic.List<IntPtr>();
for (var index = 0; index < 64; index++)
{
    using var tiny = Bitmap(1, 1, new SKColor(1, 2, 3, 4));
    handles.Add((IntPtr)(Method("CreateImageTexture").Invoke(renderer, new object[] { tiny, Format.R8G8B8A8_UNorm })
        ?? throw new InvalidOperationException("bounded texture handle missing")));
}
try
{
    using var overflow = Bitmap(1, 1, new SKColor(1, 2, 3, 4));
    _ = Method("CreateImageTexture").Invoke(renderer, new object[] { overflow, Format.R8G8B8A8_UNorm });
    throw new InvalidOperationException("65th native texture was accepted");
}
catch (TargetInvocationException exception) when (exception.InnerException is InvalidOperationException)
{
}
foreach (var texture in handles) Method("RemoveImageTexture").Invoke(renderer, new object[] { texture });

((IDisposable)renderer).Dispose();
Console.WriteLine("PASS: native texture pixels, send acknowledgement, and delete lifecycle");
