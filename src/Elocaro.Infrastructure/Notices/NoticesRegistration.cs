using Elocaro.Application.Admin;
using Elocaro.Application.Files;
using Elocaro.Application.Notices;
using Elocaro.Application.People;
using Elocaro.Application.Todos;
using Elocaro.Infrastructure.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Infrastructure.Notices;

/// <summary>Registrations of the Notices module.</summary>
internal static class NoticesRegistration
{
    internal static IServiceCollection AddNoticesModule(this IServiceCollection services)
    {
        services.AddScoped<INotices, NoticeService>();
        services.AddScoped<IMessages, MessageService>();
        services.AddScoped<IPersonalDataSource, MessagePersonalData>();
        services.AddScoped<IFileShare, NoticeFileShare>();
        services.AddScoped<ITodoSource, MessageTodos>();
        services.AddScoped<ITodoSource, NoticeAcknowledgementTodos>();
        services.AddScoped<NoticeNotifications>();
        services.AddModuleData<Elocaro.Domain.Notices.Notice>(AppModule.Notices);
        services.AddModuleData<Elocaro.Domain.Notices.MessageThread>(AppModule.Notices);
        return services;
    }
}
