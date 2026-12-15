namespace XHealth.Domain.Hosts;

public sealed record Host (
    Guid Id,
    string Name,
    string? AgentId,
    string ApiKeyPrefix,
    byte[] ApiKeyHash,
    bool Enabled,
    DateTimeOffset CreatedAt);

/*
WE ARE BACK WITH IN-FILE LESSONS

sealed keyword

- JIT devirtualization (faster execution, debloating of unececcary methods)
- Compile Time safety (cachting errors in production, because no subclass could implement a sealed one)
- Smaller IL and metadata (no reason for extra virtual things)
- Faster Pattern Maching and Equality checks

SUM SUMARUM: lighter, debloated custom dataTypes if i can describe like that
*/

// Notes for future me: thats the record of host rows in my DB, you have multiple hosts on one instance of API