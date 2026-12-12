namespace LocalMimu.Models;
public record GroupKeyAckPayload(Guid GroupId, Guid SenderId, Guid TargetUserId);