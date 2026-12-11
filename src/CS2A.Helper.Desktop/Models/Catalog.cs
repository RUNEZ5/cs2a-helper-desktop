namespace CS2A.Helper.Desktop.Models;

public sealed record Lottery(int Id, string Name, string Price, string Period, int CycleMinutes, string DepositCondition, string ImageUrl = "", string RoundTimerText = "ОЖИДАНИЕ ДАННЫХ");
public static class Catalog
{
    public static readonly string[] Mirrors = ["cs2a.run", "csgouv.run", "cs2run.bet", "cs2b.run", "cs2t.run", "runcase.org", "csgorun.games"];
    public static readonly Lottery[] Lotteries =
    [
        new(180, "Glock-18 | Umbral Rabbit (Minimal Wear)", "1$", "hour", 60, "от 1$ пополнений за последние 24 часа"),
        new(198, "Charm | Lil' Dumplin'", "1$", "hour", 60, "от 5$ пополнений за последние 24 часа"),
        new(181, "USP-S | Alpine Camo (Minimal Wear)", "1$", "hour", 60, "от 10$ пополнений за последние 24 часа"),
        new(182, "SSG 08 | Rapid Transit (Field-Tested)", "1$", "hour", 60, "от 20$ пополнений за 7 дней"),
        new(183, "AWP | Capillary (Minimal Wear)", "1$", "hour", 60, "от 50$ пополнений за 30 дней"),
        new(184, "AWP | Crakow! (Minimal Wear)", "100$", "day", 1440, "от 100$ пополнений за последние 24 часа"),
        new(185, "Glock-18 | Fully Tuned (Well-Worn)", "80$", "day", 1440, "от 80$ пополнений за последние 24 часа"),
        new(186, "AK-47 | Inheritance (Battle-Scarred)", "50$", "day", 1440, "от 50$ пополнений за последние 24 часа"),
        new(187, "USP-S | Sleeping Potion (Factory New)", "20$", "day", 1440, "от 20$ пополнений за последние 24 часа"),
        new(188, "Dual Berettas | Sweet Little Angels (Minimal Wear)", "10$", "day", 1440, "от 10$ пополнений за последние 24 часа"),
        new(189, "★ Kukri Knife | Urban Masked (Minimal Wear)", "100$", "week", 10080, "от 50$ пополнений за 7 дней"),
        new(190, "AWP | Queen's Gambit (Field-Tested)", "100$", "week", 10080, "от 100$ пополнений за 7 дней"),
        new(199, "★ Hydra Gloves | Case Hardened (Field-Tested)", "100$", "week", 10080, "от 200$ пополнений за 7 дней"),
        new(191, "AK-47 | The Oligarch (Field-Tested)", "100$", "week", 10080, "от 300$ пополнений за 7 дней"),
        new(192, "M4A1-S | Party Animal (Factory New)", "100$", "week", 10080, "от 500$ пополнений за 7 дней"),
        new(193, "★ Nomad Knife | Doppler (Factory New)", "500$", "month", 43200, "от 50$ пополнений за 30 дней"),
        new(194, "★ Skeleton Knife | Slaughter (Minimal Wear)", "500$", "month", 43200, "от 100$ пополнений за 30 дней"),
        new(195, "★ Talon Knife | Case Hardened (Field-Tested)", "500$", "month", 43200, "от 300$ пополнений за 30 дней"),
        new(196, "★ Stiletto Knife | Slaughter (Factory New)", "500$", "month", 43200, "от 500$ пополнений за 30 дней"),
        new(197, "★ Driver Gloves | Imperial Plaid (Minimal Wear)", "500$", "month", 43200, "от 1000$ пополнений за 30 дней"),
        new(200, "★ Nomad Knife | Doppler (Factory New)", "500$", "old", 43200, "от 5000$ пополнений за всё время"),
        new(201, "★ Skeleton Knife | Ultraviolet (Field-Tested)", "300$", "old", 43200, "от 3000$ пополнений за всё время"),
        new(202, "★ Nomad Knife | Damascus Steel (Factory New)", "200$", "old", 10080, "от 2000$ пополнений за всё время"),
        new(203, "★ Paracord Knife | Ultraviolet (Battle-Scarred)", "100$", "old", 10080, "от 1000$ пополнений за всё время"),
        new(204, "USP-S | Cyrex (Battle-Scarred)", "5$", "old", 240, "от 500$ пополнений за всё время")
    ];
}
