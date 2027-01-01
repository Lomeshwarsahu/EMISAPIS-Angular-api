using System.Collections;
using System.Globalization;
using System.Reflection;
using EMISAPIS.DTOS;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace EMISAPIS.Helpers
{
    /// <summary>
    /// Server-side paging for a report action that returns a list, without changing its query.
    /// <c>?page=1&amp;rows=50</c> returns one page as <see cref="PagedListDto{T}"/>;
    /// <c>?page=0</c> returns every matching row (Excel export); without <c>page</c> nothing changes.
    /// Optional: <c>search</c>, <c>sortBy</c>, <c>sortDir</c>. Default order: newest <c>latestBy</c> date first.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class PagedReportAttribute : ActionFilterAttribute
    {
        private static readonly string[] DateFormats = { "dd/MM/yyyy", "dd-MM-yyyy", "yyyy-MM-dd" };
        private readonly string _latestBy;

        public PagedReportAttribute(string latestBy) => _latestBy = latestBy;

        /// <summary>
        /// Search word by word: a row matches when every word is somewhere in it, in any order or column.
        /// Off: the whole text must be in one column exactly as typed. Ids and Parts are not searched, because they are not shown.
        /// </summary>
        public bool SearchWords { get; set; }

        /// <summary>
        /// With SearchWords: also accept a similar spelling in this column (anesthesia finds Anaesthesia); exact matches come first.
        /// When nothing matches at all, the rows with the closest spelling in any text column are returned.
        /// </summary>
        public string? SimilarIn { get; set; }

        private const int NoMatch = 1000;

        /// <summary>
        /// Wrong letters between the typed word and the nearest word of the text; the saved word may be longer than the typed one.
        /// Close: same first letter, 1 wrong letter from 6 letters and 2 from 8. Loose: 1 from 4, 2 from 6, 3 from 9.
        /// </summary>
        private static int Distance(string typed, string text, bool loose)
        {
            var length = typed.Length;
            var allowed = loose ? (length < 4 ? 0 : length < 6 ? 1 : length < 9 ? 2 : 3) : (length < 6 ? 0 : length < 8 ? 1 : 2);
            if (allowed == 0 || !typed.All(char.IsLetter)) return NoMatch;
            var best = NoMatch;
            foreach (var word in System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), "[^a-z]+"))
            {
                if (word.Length < length - allowed || (!loose && word[0] != typed[0])) continue;
                var row = Enumerable.Range(0, word.Length + 1).ToArray();
                for (var i = 1; i <= length; i++)
                {
                    var diagonal = row[0];
                    row[0] = i;
                    for (var j = 1; j <= word.Length; j++)
                    {
                        var next = Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (typed[i - 1] == word[j - 1] ? 0 : 1));
                        diagonal = row[j];
                        row[j] = next;
                    }
                }
                best = Math.Min(best, row.Min());
            }
            return best <= allowed ? best : NoMatch;
        }

        private static bool ContainsWord(string[] values, string word)
        {
            if (word == "₹" || values.Any(v => v.Contains(word, StringComparison.OrdinalIgnoreCase))) return true;
            var amount = word.Replace(",", "").Replace("₹", ""); // amounts are shown as ₹ 1,353,535.00
            return amount != word && amount.Length > 0 && decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out _)
                && values.Any(v => v.Contains(amount, StringComparison.Ordinal));
        }

        private List<object> FindWords(List<object> items, PropertyInfo[] props, string search)
        {
            var words = search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var shown = props.Where(p => !p.Name.EndsWith("Id", StringComparison.Ordinal) && p.Name != "Parts").ToArray();
            var rows = items.Select(item => (Item: item, Values: shown.Select(p => Convert.ToString(p.GetValue(item), CultureInfo.InvariantCulture) ?? "").ToArray())).ToList();
            var exact = rows.Where(r => words.All(w => ContainsWord(r.Values, w))).Select(r => r.Item).ToList();
            if (SimilarIn == null) return exact;

            // The same names repeat on thousands of rows, so each text is compared once per word.
            var known = new Dictionary<(string, string, bool), int>();
            int Near(string word, string text, bool loose)
            {
                var key = (word, text, loose);
                if (!known.TryGetValue(key, out var distance)) known[key] = distance = Distance(word.ToLowerInvariant(), text, loose);
                return distance;
            }

            var name = Array.FindIndex(shown, p => p.Name == SimilarIn);
            if (name >= 0)
            {
                var found = new HashSet<object>(exact, ReferenceEqualityComparer.Instance);
                exact.AddRange(rows.Where(r => !found.Contains(r.Item)
                    && words.All(w => ContainsWord(r.Values, w) || Near(w, r.Values[name], false) < NoMatch)).Select(r => r.Item));
            }
            if (exact.Count > 0) return exact;

            var texts = Enumerable.Range(0, shown.Length).Where(i => shown[i].PropertyType == typeof(string)).ToArray();
            var near = rows.Select(r => (r.Item, Distance: words.Sum(w => ContainsWord(r.Values, w) ? 0 : texts.Select(i => Near(w, r.Values[i], true)).DefaultIfEmpty(NoMatch).Min())))
                .Where(r => r.Distance < NoMatch).ToList();
            if (near.Count == 0) return exact;
            var closest = near.Min(r => r.Distance);
            return near.Where(r => r.Distance == closest).Select(r => r.Item).ToList();
        }

        public override void OnActionExecuted(ActionExecutedContext context)
        {
            var query = context.HttpContext.Request.Query;
            if (!int.TryParse(query["page"], out var page) || page < 0) return;
            if (context.Result is not OkObjectResult { Value: IEnumerable source } || source is string) return;

            var items = source.Cast<object>().ToList();
            var props = items.Count == 0
                ? Array.Empty<PropertyInfo>()
                : items[0].GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0).ToArray();

            var search = query["search"].ToString().Trim();
            if (search.Length > 0 && SearchWords)
            {
                items = FindWords(items, props, search);
            }
            else if (search.Length > 0)
            {
                var searchable = props.Where(p => p.PropertyType == typeof(string) || p.PropertyType.IsValueType).ToArray();
                items = items.Where(row => searchable.Any(p =>
                    Convert.ToString(p.GetValue(row), CultureInfo.InvariantCulture)?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)).ToList();
            }

            // OrderBy is stable, so rows with the same value keep the query's own order on every page.
            var sortBy = query["sortBy"].ToString();
            var sort = props.FirstOrDefault(p => p.Name == sortBy);
            if (sort != null)
            {
                items = Sort(items, sort, string.Equals(query["sortDir"], "desc", StringComparison.OrdinalIgnoreCase));
            }
            else if (props.FirstOrDefault(p => p.Name == _latestBy) is { } latest)
            {
                items = Sort(items, latest, true);
            }

            if (page == 0)
            {
                context.Result = new OkObjectResult(items);
                return;
            }
            var size = int.TryParse(query["rows"], out var rows) ? Math.Clamp(rows, 1, 500) : 50;
            context.Result = new OkObjectResult(new PagedListDto<object>
            {
                Items = items.Skip((int)Math.Min((page - 1L) * size, int.MaxValue)).Take(size).ToList(),
                TotalCount = items.Count,
                Page = page,
                PageSize = size
            });
        }

        private static List<object> Sort(List<object> items, PropertyInfo prop, bool descending)
        {
            if (prop.PropertyType != typeof(string))
            {
                return typeof(IComparable).IsAssignableFrom(Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType)
                    ? (descending ? items.OrderByDescending(prop.GetValue) : items.OrderBy(prop.GetValue)).ToList()
                    : items;
            }
            var isDate = items.Select(row => prop.GetValue(row) as string).Where(v => !string.IsNullOrWhiteSpace(v)).Take(20).All(v => IsDate(v, out _));
            if (isDate)
            {
                return (descending ? items.OrderByDescending(row => DateKey(prop.GetValue(row) as string)) : items.OrderBy(row => DateKey(prop.GetValue(row) as string))).ToList();
            }
            return (descending
                ? items.OrderByDescending(row => prop.GetValue(row) as string, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(row => prop.GetValue(row) as string, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        private static bool IsDate(string? text, out DateTime date) =>
            DateTime.TryParseExact(text?.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

        /// <summary>Typing mistakes such as year 2917 must not come first as "latest".</summary>
        private static DateTime DateKey(string? text) =>
            IsDate(text, out var date) && date < DateTime.Today.AddYears(2) ? date : DateTime.MinValue;
    }
}
