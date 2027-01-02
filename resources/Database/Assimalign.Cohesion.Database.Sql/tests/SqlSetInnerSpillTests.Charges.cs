namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSetInnerSpillTests
{
    // Unspilled charges with the projected input cells retained.
    private static (long Grant, long Peak) BaseFittingMemory(int shape) => shape switch
    {
        0 => (1048576, 690048),
        1 => (1048576, 550304),
        2 => (524288, 444000),
        3 => (524288, 403456),
        4 => (524288, 379856),
        5 => (524288, 518080),
        6 => (1048576, 720896),
        7 => (524288, 524288),
        8 => (2097152, 1228800),
        9 => (1048576, 532480),
        10 => (1048576, 531664),
        11 => (1048576, 532480),
        12 => (262144, 115200),
        13 => (262144, 115200),
        14 => (1048576, 531664),
        15 => (262144, 115968),
        16 => (2097152, 910416),
        17 => (1048576, 557056),
        18 => (524288, 393216),
        19 => (16777216, 7506536),
        _ => throw new System.ArgumentOutOfRangeException(nameof(shape)),
    };
}
