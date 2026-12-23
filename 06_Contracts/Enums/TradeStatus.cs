namespace ThatsMyQuant.Contracts.Enums;

public enum TradeStatus
{
    Pending,
    Queued,
    Processing,
    Executed,
    Rejected,
    Failed,
    DeadLetter,
    /// <summary>Submitted, but the venue gave no usable answer. Not the same as "not filled".</summary>
    Unknown
}
