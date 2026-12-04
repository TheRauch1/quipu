using System.Text.Json;
using Quipu.Config;

namespace Quipu.Tests;

public sealed class LenientStringConverterTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new LenientStringConverter() },
    };

    [Fact]
    public void Numbers_and_booleans_are_read_into_string_params()
    {
        var p = JsonSerializer.Deserialize<ModelProfile>(
            """{"gpuLayers": 99, "ctxSize": 8192, "args": ["--top-k", 20, "--temp", 0.6, "--foo", true]}""", Json)!;

        Assert.Equal("99", p.GpuLayers);
        Assert.Equal(8192, p.CtxSize);
        Assert.Equal(["--top-k", "20", "--temp", "0.6", "--foo", "true"], p.Args);
    }

    [Fact]
    public void Strings_and_nulls_are_unchanged()
    {
        var p = JsonSerializer.Deserialize<ModelProfile>("""{"gpuLayers": "auto", "description": null}""", Json)!;

        Assert.Equal("auto", p.GpuLayers);
        Assert.Null(p.Description);
    }
}
