using Meguri.Validation;

namespace Meguri.Tests {
    public class SearchWildcardEscapeTests {
        [Theory]
        [InlineData("", "")]
        [InlineData("normal", "normal")]
        [InlineData("100%", @"100\%")]
        [InlineData("r_18", @"r\_18")]
        [InlineData(@"a\b", @"a\\b")]
        [InlineData(@"100%_test\path", @"100\%\_test\\path")]
        public void EscapeLikeWildcards_EscapesBackslashPercentAndUnderscoreInOrder(string input, string expected) {
            Assert.Equal(expected, SearchQueryHelper.EscapeLikeWildcards(input));
        }

        [Fact]
        public void ToContainsPattern_WrapsEscapedValueWithOuterPercentWildcards() {
            Assert.Equal(@"%50\%\_off\\%", SearchQueryHelper.ToContainsPattern(@"50%_off\"));
        }
    }
}
