using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using XHealth.Api.Auth;

namespace XHealth.Api.Realtime;

[Authorize(Policy = AuthenticationSchemes.DashboardPolicy)]
public sealed class MetricsHub : Hub
{
    public Task JoinOverview() => Groups.AddToGroupAsync(Context.ConnectionId, "overview");
    public Task LeaveOverview() => Groups.RemoveFromGroupAsync(Context.ConnectionId, "overview");
    public Task JoinHost(Guid hostId) => Groups.AddToGroupAsync(Context.ConnectionId, HostGroup(hostId));
    public Task LeaveHost(Guid hostId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, HostGroup(hostId));

    internal static string HostGroup(Guid hostId) => $"host:{hostId}";
}
