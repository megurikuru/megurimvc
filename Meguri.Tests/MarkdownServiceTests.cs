using Meguri.Services;

namespace Meguri.Tests {
    public class MarkdownServiceTests {
        private readonly MarkdownService _service = new();

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ToSafeHtml_ReturnsEmptyForBlankInput(string? markdown) {
            Assert.Equal(string.Empty, _service.ToSafeHtml(markdown));
        }

        [Fact]
        public void ToSafeHtml_RemovesScriptAndEventHandlers() {
            var html = _service.ToSafeHtml("<script>alert('xss')</script><img src=\"https://example.com/image.png\" onerror=\"alert(1)\">");

            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("alert", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("onerror", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("https://example.com/image.png", html);
        }

        [Fact]
        public void ToSafeHtml_RemovesUnsafeLinksAndAddsSafeAttributesToExternalLinks() {
            var html = _service.ToSafeHtml("[unsafe](javascript:alert(1)) [safe](https://example.com)");

            Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("alert", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("href=\"https://example.com\"", html);
            Assert.Contains("target=\"_blank\"", html);
            Assert.Contains("rel=\"noopener noreferrer\"", html);
        }

        [Fact]
        public void ToSafeHtml_RemovesProtocolRelativeImagesAndKeepsTaskListCheckboxDisabled() {
            var html = _service.ToSafeHtml("![unsafe](//example.com/image.png)\n\n- [x] done");

            Assert.DoesNotContain("//example.com/image.png", html);
            Assert.Contains("type=\"checkbox\"", html);
            Assert.Contains("disabled", html);
            Assert.Contains("checked", html);
        }

        [Fact]
        public void ToPlainText_RemovesMarkdownFormattingAndNormalizesWhitespace() {
            var plain = _service.ToPlainText("**bold**\n\n[link](https://example.com)");

            Assert.Equal("bold link", plain);
        }
    }
}
