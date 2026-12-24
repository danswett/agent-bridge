using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

// The reply result's bindings name the copies a sent bubble may show from the thumbnail cache.
public sealed class SentImagesTests
{
    static ReplyAttachment File(string id, string type) =>
        new() { Id = id, Name = id + ".png", Type = type, Bytes = [1], Sha256 = "" };

    [Fact]
    public void Only_bound_images_with_an_at_reference_are_kept()
    {
        var image = File("a", "image/png");
        var text = File("b", "text/plain");
        var other = File("c", "image/jpeg");
        using var result = JsonDocument.Parse("""
            {"attachments":[
              {"id":"a","ref":"@C:\\h\\attachments\\0123-a.png"},
              {"id":"b","ref":"@C:\\h\\attachments\\4567-b.txt"},
              {"id":"c","ref":"C:\\h\\attachments\\89ab-c.jpg"},
              {"id":"d","ref":"@C:\\h\\attachments\\cdef-d.png"},
              {"id":"a"},
              "bad"
            ]}
            """);

        var found = ReplyViewModel.SentImages(result.RootElement, [image, text, other]);

        var only = Assert.Single(found);
        Assert.Equal(@"C:\h\attachments\0123-a.png", only.Ref);
        Assert.Same(image, only.File);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"attachments":{}}""")]
    [InlineData("null")]
    public void A_result_without_bindings_keeps_nothing(string json)
    {
        using var result = JsonDocument.Parse(json);
        Assert.Empty(ReplyViewModel.SentImages(result.RootElement, [File("a", "image/png")]));
        Assert.Empty(ReplyViewModel.SentImages(default, [File("a", "image/png")]));
    }
}
