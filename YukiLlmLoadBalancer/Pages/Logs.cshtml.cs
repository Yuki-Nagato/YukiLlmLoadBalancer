using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using YukiLlmLoadBalancer.Logging;

namespace YukiLlmLoadBalancer.Pages;

public class LogsModel(LogStore store) : PageModel {
    [BindProperty(SupportsGet = true)]
    public LogFilter Filter { get; set; } = new();
    public List<RequestLog> Rows { get; private set; } = [];

    public void OnGet() {
        Filter.PageNumber = Math.Max(1, Filter.PageNumber);
        if (ModelState.IsValid) {
            Rows = store.Search(Filter);
        }
    }
}
