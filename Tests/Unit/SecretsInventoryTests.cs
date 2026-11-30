using SmartBase.Database;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Менеджер паролей сохраняет доступ по админству базы, состояние паролей SQLite/PostgreSQL,
/// порядок строк и объяснение места настройки. Значения секретов в описи не показываются.
/// </summary>
public sealed class SecretsInventoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 13, 12, 0, 0, TimeSpan.Zero);

    // ── Данные ────────────────────────────────────────────────────────────────

    private static InventoryDatabase Sqlite(int id, string name, bool admin = true,
                                            bool hasPassword = false, bool access = true,
                                            DateTimeOffset? unlock = null) =>
        new(id, name, admin, IsPostgres: false,
            Path: $@"C:\Базы\{name}.db", PgHost: "", PgPort: 5432, PgDatabase: "",
            HasServerPassword: false,
            HasPassword: hasPassword, PasswordAccessEnabled: access, LastPasswordUnlock: unlock);

    private static InventoryDatabase Postgres(int id, string name, bool admin = true,
                                              bool serverPassword = true) =>
        new(id, name, admin, IsPostgres: true,
            Path: "postgres://pg.zavod.local:5433/orders", PgHost: "pg.zavod.local", PgPort: 5433,
            PgDatabase: "orders", HasServerPassword: serverPassword,
            HasPassword: false, PasswordAccessEnabled: true, LastPasswordUnlock: null);

    private static InventoryListing Build(IReadOnlyList<InventoryDatabase> databases) =>
        SecretsInventory.Build(new InventoryFacts(databases), Now);

    private static SecretEntry Only(InventoryListing listing, SecretKind kind) =>
        Assert.Single(listing.Entries, e => e.Kind == kind);

    // ── Кто что видит ─────────────────────────────────────────────────────────

    /// <summary>
    /// Человек без админства открытых баз видит объяснение вместо списка паролей.
    /// </summary>
    [Fact]
    public void Someone_who_administers_no_open_database_sees_only_the_stub()
    {
        var listing = Build([Sqlite(1, "Склад", admin: false, hasPassword: true)]);

        Assert.False(listing.Admin);
        Assert.Empty(listing.Entries);

        Assert.Equal("Нет прав администратора", SecretsInventory.NoAccessTitle);
        Assert.Contains("только администратор", SecretsInventory.NoAccessText);
    }

    /// <summary>Открытых баз нет — спрашивать об админстве некого, и видеть нечего.</summary>
    [Fact]
    public void Without_open_databases_there_is_no_admin()
    {
        var listing = Build([]);

        Assert.False(listing.Admin);
        Assert.Empty(listing.Entries);
    }

    /// <summary>Пароль базы — только ее администратору: чужой базой он не распоряжается.</summary>
    [Fact]
    public void A_database_password_is_shown_only_to_its_admin()
    {
        var listing = Build([Sqlite(1, "Склад"), Sqlite(2, "Бухгалтерия", admin: false)]);

        Assert.True(listing.Admin);
        Assert.Equal([1], listing.Entries.Where(e => e.Kind == SecretKind.DatabasePassword)
                                         .Select(e => e.Id));
    }

    /// <summary>Пароль сервера — только у базы PostgreSQL и только ее администратору.</summary>
    [Fact]
    public void A_server_password_needs_postgres_and_admin()
    {
        var listing = Build([Postgres(1, "Заказы"), Postgres(2, "Чужая", admin: false),
                             Sqlite(3, "Склад")]);

        Assert.Equal([1], listing.Entries.Where(e => e.Kind == SecretKind.PgPassword)
                                         .Select(e => e.Id));
    }

    // ── Названия и пути ───────────────────────────────────────────────────────

    [Fact]
    public void Titles_name_the_kind_and_the_engine()
    {
        var listing = Build([Sqlite(1, "Склад"), Postgres(2, "Заказы")]);

        Assert.Equal(
            ["Пароль базы PostgreSQL «Заказы»",
             "Пароль базы SQLite «Склад»",
             "Пароль сервера PostgreSQL для базы «Заказы»"],
            listing.Entries.Select(e => e.Title).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_third_line_says_where_the_secret_lives()
    {
        var listing = Build([Sqlite(1, "Склад"), Postgres(2, "Заказы")]);

        Assert.Equal(@"C:\Базы\Склад.db",
                     listing.Entries.Single(e => e.Kind == SecretKind.DatabasePassword && e.Id == 1).Where);
        Assert.Equal("pg.zavod.local:5433/orders",
                     listing.Entries.Single(e => e.Kind == SecretKind.DatabasePassword && e.Id == 2).Where);
        Assert.Equal("pg.zavod.local:5433/orders", Only(listing, SecretKind.PgPassword).Where);
    }

    [Fact]
    public void A_server_without_a_host_says_so()
    {
        Assert.Equal("сервер не указан", SecretsInventory.ServerOf("", 5432, "orders"));
    }

    // ── Пароль базы ───────────────────────────────────────────────────────────

    [Fact]
    public void A_database_without_a_password_is_a_grey_empty_place()
    {
        var entry = Only(Build([Sqlite(1, "Склад")]), SecretKind.DatabasePassword);

        Assert.Equal("не установлен", entry.Status);
        Assert.Equal(SecretTone.Muted, entry.Tone);
        Assert.Equal(SecretState.NotSet, entry.State);
    }

    /// <summary>
    /// Пароль задан, но вход по паролю выключен — ЗЕЛЕНЫМ: строка отвечает на вопрос «пароль тут
    /// есть?», а не «пускает ли он прямо сейчас». Пароль никуда не делся и заработает, как только
    /// тумблер вернут; серым он звал бы чинить исправное. Что он сейчас не пускает, сказано
    /// словами в самом статусе. Дата последнего входа при этом не показывается.
    /// </summary>
    [Fact]
    public void A_password_behind_a_switched_off_login_stays_green()
    {
        var entry = Only(Build([Sqlite(1, "Склад", hasPassword: true, access: false,
                                       unlock: Now.AddDays(-3))]),
                         SecretKind.DatabasePassword);

        Assert.Equal("установлен · вход по паролю выключен", entry.Status);
        Assert.Equal(SecretTone.Good, entry.Tone);
        Assert.Equal(SecretState.Set, entry.State);
    }

    [Fact]
    public void A_working_password_shows_the_last_login_by_password()
    {
        var moment = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);

        var entry = Only(Build([Sqlite(1, "Склад", hasPassword: true, unlock: moment)]),
                         SecretKind.DatabasePassword);

        Assert.Equal($"установлен · последний вход по паролю {moment.ToLocalTime():dd.MM.yyyy}",
                     entry.Status);
        Assert.Equal(SecretTone.Good, entry.Tone);
    }

    [Fact]
    public void A_working_password_without_a_known_login_is_just_set()
    {
        var entry = Only(Build([Sqlite(1, "Склад", hasPassword: true)]),
                         SecretKind.DatabasePassword);

        Assert.Equal("установлен", entry.Status);
        Assert.Equal(SecretTone.Good, entry.Tone);
    }

    /// <summary>
    /// Пароль базы «давно не нужным» не называется никогда: паролем входит новичок, а новички
    /// приходят раз в год. Снимать пароль по такой отметке значило бы ломать прием людей.
    /// </summary>
    [Fact]
    public void A_database_password_is_never_called_dead()
    {
        var listing = Build([Sqlite(1, "Склад", hasPassword: true, unlock: Now.AddYears(-2))]);
        var entry   = Only(listing, SecretKind.DatabasePassword);

        Assert.False(SecretsInventory.Stale(entry, Now));
        Assert.DoesNotContain("давно", entry.Status);
        Assert.Equal(SecretTone.Good, entry.Tone);
    }

    // ── Пароль сервера ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true,  "установлен",    SecretTone.Good)]
    [InlineData(false, "не установлен", SecretTone.Muted)]
    public void A_server_password_is_set_or_not(bool saved, string status, SecretTone tone)
    {
        var entry = Only(Build([Postgres(1, "Заказы", serverPassword: saved)]), SecretKind.PgPassword);

        Assert.Equal(status, entry.Status);
        Assert.Equal(tone, entry.Tone);
        Assert.False(SecretsInventory.Stale(entry, Now));
    }

    // ── Значения не показываются ──────────────────────────────────────────────

    /// <summary>
    /// Значение секрета опись не показывает ни у одной строки: его можно заменить или удалить, но
    /// не прочитать. Зато каждая строка говорит, где секрет настраивается.
    /// </summary>
    [Fact]
    public void No_row_reveals_a_value_and_every_row_says_where_it_is_set_up()
    {
        var listing = Build([Sqlite(1, "Склад", hasPassword: true), Postgres(2, "Заказы")]);

        Assert.DoesNotContain(typeof(SecretEntry).GetProperties(), p => p.Name == "Revealable");
        Assert.All(listing.Entries, e => Assert.NotEmpty(e.Setup));
    }

    // ── Порядок ───────────────────────────────────────────────────────────────

    /// <summary>Заданные пароли идут раньше пустых мест, внутри — по роду и имени.</summary>
    [Fact]
    public void Set_passwords_first_empty_last_then_kind_and_name()
    {
        var listing = Build([Sqlite(1, "Без пароля"),
                             Sqlite(2, "Склад", hasPassword: true),
                             Sqlite(3, "Архив", hasPassword: true),
                             Postgres(4, "Заказы")]);

        Assert.Equal(["Пароль базы SQLite «Архив»", "Пароль базы SQLite «Склад»",
                      "Пароль сервера PostgreSQL для базы «Заказы»",
                      "Пароль базы PostgreSQL «Заказы»", "Пароль базы SQLite «Без пароля»"],
                     listing.Entries.Select(e => e.Title));
    }

    // ── Тексты, сверенные с кодом ─────────────────────────────────────────────

    /// <summary>
    /// Каждая строка называет место в ПРОГРАММЕ, где секрет настраивается целиком: человек пришел
    /// сюда, чтобы не рыскать по разделам, и уйти отсюда с пустыми руками не должен. Раньше путь
    /// лежал в подсказке — ее надо было вызвать и дождаться; теперь он стоит строкой сразу под
    /// состоянием.
    /// </summary>
    [Fact]
    public void Every_row_names_where_the_secret_is_set_up()
    {
        var listing = Build([Sqlite(1, "Склад", hasPassword: true), Postgres(2, "Заказы")]);

        // Не Only: баз в описи две, и строк пароля базы тоже две — здесь проверяется текст рода,
        // а не то, сколько строк этого рода вышло.
        string Setup(SecretKind kind) => listing.Entries.First(e => e.Kind == kind).Setup;

        Assert.Contains("Профиль → Панель администратора", Setup(SecretKind.DatabasePassword));
        Assert.Contains("Настройки → Управление базой данных", Setup(SecretKind.PgPassword));

        // Ни устройства хранения, ни имен операционных систем: строка отвечает на вопрос «куда
        // идти менять», и все остальное в ней только мешает его прочитать.
        foreach (var entry in listing.Entries)
            foreach (var noise in new[] { "Windows", "macOS", "Linux", "DPAPI", "policy.json",
                                          "HKLM", "/etc/smartbase", "app.db" })
                Assert.DoesNotContain(noise, entry.Setup);
    }

    /// <summary>
    /// Цвет состояния идет по одному правилу на всю опись: место без пароля серое, заброшенный
    /// секрет красный, все остальное зеленое. Правило проверяется на самой функции — иначе
    /// шестая строка описи заведет себе шестой оттенок.
    /// </summary>
    [Theory]
    [InlineData(SecretState.NotSet, false, SecretTone.Muted)]
    [InlineData(SecretState.Set,    false, SecretTone.Good)]
    [InlineData(SecretState.Set,    true,  SecretTone.Alarm)]
    public void The_tone_follows_one_rule(SecretState state, bool stale, SecretTone expected) =>
        Assert.Equal(expected, SecretsInventory.ToneOf(state, stale));

    /// <summary>Каждая строка описи красится этим же правилом, а не своим собственным.</summary>
    [Fact]
    public void Every_row_takes_its_tone_from_that_rule()
    {
        var listing = Build(
            [Sqlite(1, "Склад", hasPassword: true, access: false), Sqlite(2, "Пустая"),
             Postgres(3, "Заказы"), Postgres(4, "Без пароля сервера", serverPassword: false)]);

        Assert.All(listing.Entries,
                   e => Assert.Equal(SecretsInventory.ToneOf(e.State, SecretsInventory.Stale(e, Now)),
                                     e.Tone));
    }

    /// <summary>
    /// Опись обязана сказать, ГДЕ менять пароль сервера, и назвать путь, который существует:
    /// «Управление базой данных» и шестеренка у базы. Прежний путь «Настройки → Базы данных →
    /// Изменить» в программе не существовал вовсе.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_server_password_says_where_it_is_changed(bool saved)
    {
        var entry = Only(Build([Postgres(1, "Заказы", serverPassword: saved)]), SecretKind.PgPassword);

        Assert.Contains("Управление базой данных", entry.Setup);
        Assert.Contains("шестеренка у базы", entry.Setup);
        Assert.DoesNotContain("«Изменить»", entry.Setup);
    }

    /// <summary>
    /// Снятие пароля при уже выключенном входе ничего не меняет для пользователей — и вопрос не
    /// пугает последствием, которого не будет.
    /// </summary>
    [Fact]
    public void Removing_a_password_does_not_promise_what_the_switch_already_did()
    {
        var open   = SecretsInventory.RemovePasswordQuestion("Склад", passwordAccessEnabled: true);
        var closed = SecretsInventory.RemovePasswordQuestion("Склад", passwordAccessEnabled: false);

        Assert.StartsWith("Убрать пароль базы «Склад»?", open);
        Assert.Contains("перестанет работать", open);

        Assert.StartsWith("Убрать пароль базы «Склад»?", closed);
        Assert.DoesNotContain("перестанет работать", closed);
        // Способ входа у базы и так «Подтверждение администратора» — терять нечего.
        Assert.Contains("ничего не изменится", closed);
    }
}
