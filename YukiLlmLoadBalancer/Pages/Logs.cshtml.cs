using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace YukiLlmLoadBalancer.Pages;

public class LogsModel(RequestLogStore store) : PageModel {
    [BindProperty(SupportsGet = true)]
    public LogFilter Filter { get; set; } = new();

    public List<RequestLog> Logs { get; private set; } = [];

    public void OnGet() => Logs = store.Search(Filter);
}
