namespace TSC.Ares;

public static class GearSide
{
    public const int LeftForward = 1;
    public const int RightForward = 2;
    public const int LeftBackward = 3;
    public const int RightBackward = 4;
    public const int CenterLeft = 5;
    public const int CenterRight = 6;
    public const int Inactive = 7;
}

public sealed class GearState
{
    public int Left { get; set; } = GearSide.LeftBackward;
    public int Right { get; set; } = GearSide.RightBackward;
    public int CenterLeft { get; set; } = GearSide.Inactive;
    public int CenterRight { get; set; } = GearSide.Inactive;

    public GearState Copy() => new()
    {
        Left = Left,
        Right = Right,
        CenterLeft = CenterLeft,
        CenterRight = CenterRight
    };

    // Each physical side owns its own key-count gear. Forward/Center/Backward
    // are internal regions used by the chart mapping, not additional physical
    // sides. A Center region indicates that its physical side is in 2K.
    public string LeftMode => CenterLeft == GearSide.CenterLeft
        ? "2K"
        : Left switch
        {
            GearSide.LeftForward => "1K",
            GearSide.LeftBackward => "3K",
            _ => "inactive"
        };

    public string RightMode => CenterRight == GearSide.CenterRight
        ? "2K"
        : Right switch
        {
            GearSide.RightForward => "1K",
            GearSide.RightBackward => "3K",
            _ => "inactive"
        };

    public bool HasCenter => CenterLeft == GearSide.CenterLeft || CenterRight == GearSide.CenterRight;

    public string GlobalMode =>
        LeftMode == RightMode && (LeftMode is "1K" or "2K" or "3K")
            ? LeftMode
            : "mixed";

    public string SideMode(string side) =>
        string.Equals(side, "left", StringComparison.OrdinalIgnoreCase)
            ? LeftMode
            : string.Equals(side, "right", StringComparison.OrdinalIgnoreCase)
                ? RightMode
                : "inactive";

    public static GearState FromStartAttribute(int attr) => attr switch
    {
        0 or 2 => new GearState { Left = GearSide.LeftForward, Right = GearSide.RightForward },
        4 => new GearState { Left = GearSide.Inactive, Right = GearSide.Inactive, CenterLeft = GearSide.CenterLeft, CenterRight = GearSide.CenterRight },
        _ => new GearState()
    };

    /// <summary>
    /// Returns whether this event represents a valid SuperFlick path at this point
    /// in the route. `direction` is the raw attribute divided by ten:
    /// 2=Attr20 left outer 1K<->3K, 4=Attr40 right outer 1K<->3K,
    /// 6=Attr60: right open-start 1K/3K->2K, left 2K->1K;
    /// 7=Attr70: left open-start 1K/3K->2K, right 2K->1K.
    /// Attrs 80/90 are the distinct outer 2K->3K paths. Forward/Backward 60/70
    /// events can be hit from either outer bank on their authored side.
    /// </summary>
    public bool CanApplySuperFlick(int direction, int track)
    {
        var position = Position(track);
        if (position is null)
            return false;
        var (side, bank, _) = position.Value;

        return direction switch
        {
            // Attr 20: outer left 1K <-> 3K. A 1K/3K bank cannot also
            // be active while the left 2K center bank is active.
            2 => side == "left" && CenterLeft != GearSide.CenterLeft &&
                 ((bank == "Forward" && Left == GearSide.LeftForward) ||
                  (bank == "Backward" && Left == GearSide.LeftBackward)),
            // Attr 40: outer right 1K <-> 3K.
            4 => side == "right" && CenterRight != GearSide.CenterRight &&
                 ((bank == "Forward" && Right == GearSide.RightForward) ||
                  (bank == "Backward" && Right == GearSide.RightBackward)),
            // Attr 60: right-side open-start 1K/3K -> 2K, or left-side 2K -> 1K.
            6 => bank switch
            {
                "Forward" or "Backward" => side == "right" &&
                    (Right is GearSide.RightForward or GearSide.RightBackward) &&
                    CenterRight != GearSide.CenterRight,
                "Center" => side == "left" && CenterLeft == GearSide.CenterLeft && Left == GearSide.Inactive,
                _ => false
            },
            // Attr 70: left-side open-start 1K/3K -> 2K, or right-side 2K -> 1K.
            7 => bank switch
            {
                "Forward" or "Backward" => side == "left" &&
                    (Left is GearSide.LeftForward or GearSide.LeftBackward) &&
                    CenterLeft != GearSide.CenterLeft,
                "Center" => side == "right" && CenterRight == GearSide.CenterRight && Right == GearSide.Inactive,
                _ => false
            },
            // Attr 80/90: outer 2K -> 3K, each only on its matching center bank.
            8 => side == "left" && bank == "Center" && CenterLeft == GearSide.CenterLeft && Left == GearSide.Inactive,
            9 => side == "right" && bank == "Center" && CenterRight == GearSide.CenterRight && Right == GearSide.Inactive,
            _ => false
        };
    }

    /// <summary>
    /// Applies the transition encoded by the SuperFlick path and its authored
    /// source bank. For outer-bank 60/70 events the source bank only identifies
    /// the open-start path; either active outer bank may reach the same 2K state.
    /// Center-bank 60/70 events retain their distinct 2K-to-1K behavior.
    /// </summary>
    public bool ApplySuperFlick(int direction, int track)
    {
        if (!CanApplySuperFlick(direction, track))
            return false;

        var position = Position(track);
        if (position is null)
            return false;

        var bank = position.Value.Bank;
        switch (direction)
        {
            case 2: // Attr 20: outer 1K <-> 3K, left bank.
                Left = bank == "Forward" ? GearSide.LeftBackward : GearSide.LeftForward;
                return true;
            case 4: // Attr 40: outer 1K <-> 3K, right bank.
                Right = bank == "Forward" ? GearSide.RightBackward : GearSide.RightForward;
                return true;
            case 6: // Attr 60: right open-start 1K/3K->2K, left 2K->1K.
                switch (bank)
                {
                    case "Forward":
                        Right = GearSide.Inactive;
                        CenterRight = GearSide.CenterRight;
                        return true;
                    case "Backward":
                        Right = GearSide.Inactive;
                        CenterRight = GearSide.CenterRight;
                        return true;
                    case "Center":
                        CenterLeft = GearSide.Inactive;
                        Left = GearSide.LeftForward;
                        return true;
                    default:
                        return false;
                }
            case 7: // Attr 70: left open-start 1K/3K->2K, right 2K->1K.
                switch (bank)
                {
                    case "Forward":
                        Left = GearSide.Inactive;
                        CenterLeft = GearSide.CenterLeft;
                        return true;
                    case "Backward":
                        Left = GearSide.Inactive;
                        CenterLeft = GearSide.CenterLeft;
                        return true;
                    case "Center":
                        CenterRight = GearSide.Inactive;
                        Right = GearSide.RightForward;
                        return true;
                    default:
                        return false;
                }
            case 8: // Attr 80: outer 2K -> 3K, left bank.
                CenterLeft = GearSide.Inactive;
                Left = GearSide.LeftBackward;
                return true;
            case 9: // Attr 90: outer 2K -> 3K, right bank.
                CenterRight = GearSide.Inactive;
                Right = GearSide.RightBackward;
                return true;
            default:
                return false;
        }
    }

    public bool IsActive(int track)
    {
        var side = NoteSide(track);
        return side == Left || side == Right || side == CenterLeft || side == CenterRight;
    }

    public static int NoteSide(int track) => track switch
    {
        >= 0 and <= 2 => GearSide.LeftForward,
        >= 3 and <= 5 => GearSide.RightForward,
        >= 6 and <= 8 => GearSide.LeftBackward,
        >= 9 and <= 11 => GearSide.RightBackward,
        12 or 13 => GearSide.CenterLeft,
        14 or 15 => GearSide.CenterRight,
        _ => GearSide.Inactive
    };

    public static (string Side, string Bank, int LocalPos)? Position(int track)
    {
        return track switch
        {
            0 => ("left", "Forward", 0),
            1 => ("left", "Forward", 1),
            2 => ("left", "Forward", 2),
            3 => ("right", "Forward", 0),
            4 => ("right", "Forward", 1),
            5 => ("right", "Forward", 2),
            6 => ("left", "Backward", 0),
            7 => ("left", "Backward", 1),
            8 => ("left", "Backward", 2),
            9 => ("right", "Backward", 0),
            10 => ("right", "Backward", 1),
            11 => ("right", "Backward", 2),
            12 => ("left", "Center", 0),
            13 => ("left", "Center", 1),
            14 => ("right", "Center", 0),
            15 => ("right", "Center", 1),
            _ => null
        };
    }

    /// <summary>
    /// Returns the canonical lane for a SuperFlick authored in the supplied
    /// source bank. Existing chart events are not normalized automatically;
    /// callers should use this only when placing a new SuperFlick or committing
    /// an explicit user move.
    ///
    /// Outer 1K/3K banks use their middle lane (L2/R2). The 2K center bank uses
    /// its inner lane: left L2 is track 13, and right R1 is track 14.
    /// </summary>
    public static int? GetSuperFlickPlacementTrack(int sourceTrack)
    {
        var position = Position(sourceTrack);
        if (position is null)
            return null;

        return (position.Value.Side, position.Value.Bank) switch
        {
            ("left", "Forward") => 1,
            ("right", "Forward") => 4,
            ("left", "Center") => 13,
            ("right", "Center") => 14,
            ("left", "Backward") => 7,
            ("right", "Backward") => 10,
            _ => null
        };
    }
}
