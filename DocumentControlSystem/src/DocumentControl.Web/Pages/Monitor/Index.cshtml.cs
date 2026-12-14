namespace DocumentControl.Web.Pages.Monitor;

using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

[Authorize(Policy = RbacPolicies.CanManageDocuments)]
public class IndexModel : PageModel
{
    private readonly IChangeTrackingService _tracker;
    private readonly IFileSystemMonitorService _fileMonitor;

    public IndexModel(
        IChangeTrackingService tracker,
        IFileSystemMonitorService fileMonitor)
    {
        _tracker = tracker;
        _fileMonitor = fileMonitor;
    }

    public IReadOnlyList<FileChangeEvent> RecentChanges { get; private set; } = [];
    public StorageConnectionStatus MonitorStatus { get; private set; }
    public string WatchPath => _fileMonitor.WatchPath;
    public string? LastErrorMessage => _fileMonitor.LastErrorMessage;

    public void OnGet()
    {
        RecentChanges = _tracker.GetRecentChanges();
        MonitorStatus = _fileMonitor.ConnectionStatus;
    }
}
