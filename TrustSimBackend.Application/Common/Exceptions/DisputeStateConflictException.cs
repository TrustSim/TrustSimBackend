namespace TrustSimBackend.Application.Common.Exceptions;

public class DisputeStateConflictException(string message, object latest, string errorCode = "DISPUTE_STATE_CHANGED")
    : TransferProofStateConflictException(message, latest, errorCode);
