using System.Text;

namespace Meguri.Validation {
    public static class SearchQueryHelper {
        public const string EscapeCharacter = "\\";

        public static string EscapeLikeWildcards(string? input) {
            if (string.IsNullOrEmpty(input)) {
                return string.Empty;
            }

            var sb = new StringBuilder(input.Length + 4);
            foreach (var ch in input) {
                if (ch is '\\' or '%' or '_') {
                    sb.Append('\\');
                }
                sb.Append(ch);
            }
            return sb.ToString();
        }

        public static string ToContainsPattern(string? input) {
            return $"%{EscapeLikeWildcards(input)}%";
        }
    }
}
