using System.Security.Claims;
using HomeworkPlatform.Web.Services;
using Microsoft.AspNetCore.Mvc;
namespace HomeworkPlatform.Web.ViewComponents;
public class NotificationBellViewComponent(NotificationCenter notifications) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync() =>
        View(await notifications.CountUnreadAsync(HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)!));
}
