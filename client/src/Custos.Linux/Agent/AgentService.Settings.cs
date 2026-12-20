using System.Text.Json;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    public const string ServiceSettingsMethod = "settings.service";

    // Administrator-only, protected by the same password gate as a desktop settings change.
    // Patch the latest settings in place so the CLI never writes a stale permission or server URL.
    public OkResult ChangeServiceSettings(JsonElement changes, string user)
    {
        try
        {
            if (_config.UpdateServiceSettings(changes).Count == 0)
            {
                throw new AgentRequestException(PipeProtocol.Errors.Invalid, Messages.NotAllowed);
            }
        }
        catch (ConfigException ex)
        {
            throw Refused(ex);
        }

        ApplyLanguage();
        Log(LogLineLevels.Info, Messages.Format(Messages.SettingsChangedBy, user));
        NoteConfigChange();
        PublishSnapshot();
        return OkResult.Instance;
    }
}
