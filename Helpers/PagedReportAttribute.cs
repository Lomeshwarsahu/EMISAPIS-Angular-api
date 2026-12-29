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
            if (search.Length > 0)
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
