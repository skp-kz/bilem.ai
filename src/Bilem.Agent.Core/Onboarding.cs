using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bilem.Agent.Core
{
    public sealed class SetupOptions
    {
        public string BasePath { get; set; }
        public string AdminUser { get; set; }
        public string AdminPassword { get; set; }
        public string Slug { get; set; }
        public bool EnableIis { get; set; }
        public bool ResetPassword { get; set; }
        public string PlatformVersion { get; set; }
        /// <summary>Человек ответил «да» на предупреждение «это контроллер домена» (IIS на DC Microsoft не рекомендует).</summary>
        public bool AllowDomainController { get; set; }
        /// <summary>Человек разрешил сменить системную регистрацию COM-коннектора с другой платформы на выбранную.</summary>
        public bool AllowComRegister { get; set; }
        /// <summary>Веб-сервер явно: iis / apache; пусто — по настройке «Сервис» → «Веб-сервер» (по умолчанию «Авто»).</summary>
        public string WebServer { get; set; }
    }

    public enum StepStatus { Pending, Running, Ok, Warn, Fail, Skipped }

    public sealed class Step
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public StepStatus Status { get; set; }
        public string Detail { get; set; }
        public DateTime? StartedAt { get; set; }
        /// <summary>Сколько шаг шёл — для таблицы шагов в тексте для поддержки.</summary>
        public TimeSpan? Duration { get; set; }
    }

    /// <summary>Что известно о базе в этом запуске — для текста поддержки; настройка могла упасть раньше, чем база попала в config.json.</summary>
    public sealed class RunFacts
    {
        public string Name { get; set; }
        public string Configuration { get; set; }
        public string ConfigVersion { get; set; }
        public string Platform { get; set; }
        public int PlatformBits { get; set; }
        /// <summary>Названия организаций базы: в тексте поддержки заменяются.</summary>
        public List<string> Organizations { get; set; } = new List<string>();

        public static RunFacts From(BaseConfig b) => b == null ? new RunFacts() : new RunFacts
        {
            Name = b.Slug, Configuration = b.DisplayName, ConfigVersion = b.Version, Platform = b.PlatformVersion, PlatformBits = b.PlatformBits,
            Organizations = (b.Print?.Addresses?.Keys ?? Enumerable.Empty<string>()).ToList(),
        };
    }

    /// <summary>Среда для текста поддержки: окно знает масштаб экрана, всё остальное — Core.</summary>
    public sealed class SupportInfo
    {
        public string Title { get; set; }
        public int ScalePercent { get; set; }
        public RunFacts Base { get; set; }
        public IList<Step> Steps { get; set; }
        public string Progress { get; set; }
        /// <summary>Номер упавшего шага; 0 — ошибки нет.</summary>
        public int FailedStep { get; set; }
        public string FailedTitle { get; set; }
        public string Error { get; set; }
        public string Hint { get; set; }
        public string Log { get; set; }
    }

    /// <summary>
    /// «Шаг 5 из 9 · 44%» в окне «Настройка базы» (stand #75, 10.11). Сделан — ✔, «внимание» или «не требуется»;
    /// процент — сделанные из общего числа. Откат на свой Apache в план не входит — с ним шагов на один больше.
    /// </summary>
    public sealed class StepProgress
    {
        public int Done { get; private set; }
        public int Total { get; private set; }
        /// <summary>Номер шага, который идёт сейчас или упал (с 1).</summary>
        public int Current { get; private set; }
        public int Percent => Total == 0 ? 0 : Done * 100 / Total;
        public bool Failed { get; private set; }
        /// <summary>Упавший шаг; null — ошибка случилась вне шагов или её нет.</summary>
        public Step FailedStep { get; private set; }

        public static bool IsDone(StepStatus s) => s == StepStatus.Ok || s == StepStatus.Warn || s == StepStatus.Skipped;

        /// <param name="finished">null — работа ещё идёт, true — закончилась успешно, false — с ошибкой.</param>
        public static StepProgress Of(IList<Step> steps, int planned, bool? finished = null)
        {
            // Повтор шага (проверки после отката на Apache) — тот же шаг, считается его последняя попытка
            var uniq = steps.GroupBy(x => x.Id).Select(g => g.Last()).ToList();
            var p = new StepProgress { Total = Math.Max(planned, uniq.Count) };
            p.Done = uniq.Count(x => IsDone(x.Status));
            var fail = finished == true ? -1 : uniq.FindLastIndex(x => x.Status == StepStatus.Fail);
            // Упавший шаг, после которого работа пошла дальше (откат на Apache), — ещё не ошибка
            p.Failed = finished == false || (fail >= 0 && steps[steps.Count - 1].Status == StepStatus.Fail);
            p.FailedStep = p.Failed && fail >= 0 ? uniq[fail] : null;
            // Успех раньше плана (диагностика без изменений) — всё равно 100%
            if (finished == true) p.Done = p.Total;
            p.Current = p.Failed && fail >= 0 ? fail + 1 : Math.Max(1, Math.Min(p.Done + 1, p.Total));
            return p;
        }

        public string Text()
        {
            if (Failed) return Txt.F("UiProgressFail", Current, Total);
            if (Done == Total) return Txt.F("UiProgressDone", Done, Total);
            return Txt.F("UiProgress", Current, Total, Percent);
        }
    }

    /// <summary>
    /// «Скопировать лог» / «Сохранить лог…» при ошибке в окне шагов (stand #75, 10.11): шапка, шаги и журнал запуска одним текстом —
    /// клиент пересылает его поддержке одним действием. Пароли в журнал не пишутся; маскировка — страховка от чужого текста (ошибки 1С, IIS).
    /// </summary>
    public static class RunLog
    {
        private static readonly Regex[] Secrets =
        {
            new Regex("(\\bPwd\\s*=\\s*)(\"(?:[^\"]|\"\")*\"|[^;\\s]*)", RegexOptions.IgnoreCase),
            new Regex("(\\b(?:password|пароль)\\s*[=:]\\s*)(\\S+)", RegexOptions.IgnoreCase),
            new Regex("(\\s/P)(\"[^\"]*\"|\\S+)"),
            new Regex("(\\bBearer\\s+)(\\S+)", RegexOptions.IgnoreCase),
        };

        public static string Mask(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            foreach (var rx in Secrets) text = rx.Replace(text, "$1***");
            return Connectors.Mask(text);
        }

        /// <summary>bilem-setup-sentis101126-2026-11-10-1825.log</summary>
        public static string FileName(string kind, string slug, DateTime at)
        {
            var s = string.IsNullOrEmpty(slug) ? "" : "-" + Regex.Replace(slug.ToLowerInvariant(), "[^a-z0-9_-]", "_");
            return $"bilem-{kind}{s}-{at:yyyy-MM-dd-HHmm}.log";
        }

        public static string Build(string title, string slug, DateTime at, IList<Step> steps, string progress, string result, string log)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"{title} · Bilem Agent {Updates.SemVer.Current}");
            if (!string.IsNullOrEmpty(slug)) sb.AppendLine($"База: {slug}");
            sb.AppendLine($"Время: {at:yyyy-MM-dd HH:mm} · {Environment.MachineName} · {Environment.OSVersion.VersionString}");
            if (!string.IsNullOrEmpty(progress)) sb.AppendLine(progress);
            if (!string.IsNullOrEmpty(result)) sb.AppendLine(result);
            sb.AppendLine();
            for (var i = 0; i < steps.Count; i++)
                sb.AppendLine($"{i + 1}. {steps[i].Title} — {Txt.S("UiStep_" + steps[i].Status)}{(string.IsNullOrEmpty(steps[i].Detail) ? "" : " — " + steps[i].Detail)}");
            sb.AppendLine();
            sb.Append(log);
            return Mask(sb.ToString());
        }

        private static readonly Regex UserPath = new Regex("(\\\\Users[\\\\/]|/Users/)[^\\\\/\"'<>|:*?\\r\\n]+", RegexOptions.IgnoreCase);
        // БИН/ИИН — 12 цифр; не хвост GUID и не часть длинного числа
        private static readonly Regex Bin = new Regex("(?<![\\w-])\\d{12}(?![\\w-])");
        private static readonly Regex OrgForm = new Regex("\\b(?:ТОО|ООО|АО|ЗАО|ОАО|ИП|ЧП|КХ|LLP|LLC|JSC)\\s+(?:[\"«„“][^\"»”\\r\\n]*[\"»”]|(?:[А-ЯЁA-Z][\\w.-]*\\s*){1,3})");

        /// <summary>Для текста поддержки: Mask, плюс имя пользователя Windows в путях, БИН и названия организаций.</summary>
        public static string Anonymize(string text, IEnumerable<string> organizations = null)
        {
            text = Mask(text);
            foreach (var org in (organizations ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).OrderByDescending(x => x.Length))
                text = Regex.Replace(text, Regex.Escape(org), "<организация>", RegexOptions.IgnoreCase);
            text = OrgForm.Replace(text, "<организация>");
            text = Bin.Replace(text, "<БИН>");
            return UserPath.Replace(text, m => m.Groups[1].Value + "<user>");
        }

        /// <summary>Одной-двумя строками: для блока ошибки и строки шага; полный текст — в журнале.</summary>
        public static string Short(string text, int max = 240)
        {
            var s = Regex.Replace(text ?? "", "\\s+", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max - 1).TrimEnd() + "…";
        }

        /// <summary>«Остановилось на шаге N «Название»: причина.» и с новой строки «Что делать: …».</summary>
        public static string Stopped(int step, string title, string error, string hint)
        {
            var s = Txt.F("UiRunStopped", step, title, Short(Mask(error)));
            return string.IsNullOrEmpty(hint) ? s : s + Environment.NewLine + Txt.S("WhatToDo") + " " + Short(Mask(hint));
        }

        private static string Cell(string s) => (s ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

        /// <summary>«Скопировать для поддержки»: готовый markdown для LLM и поддержки — среда, база, шаги, ошибка, журнал. Без секретов и персональных данных.</summary>
        public static string Support(SupportInfo i)
        {
            var b = i.Base ?? new RunFacts();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("# " + i.Title).AppendLine();
            sb.AppendLine("## " + Txt.S("SupportEnv"));
            sb.AppendLine($"- {Txt.S("SupportAgent")}: {Updates.SemVer.Current}");
            sb.AppendLine($"- Windows: {Environment.OSVersion.Version}, {Txt.F("SupportBits", Environment.Is64BitOperatingSystem ? 64 : 32)}");
            sb.AppendLine($"- {Txt.S("SupportScale")}: {i.ScalePercent}%").AppendLine();
            sb.AppendLine("## " + Txt.S("SupportBase"));
            sb.AppendLine($"- {Txt.S("SupportBaseName")}: {b.Name ?? "—"}");
            sb.AppendLine($"- {Txt.S("SupportBaseKind")}: {Txt.S("UiKindFile")}");
            sb.AppendLine($"- {Txt.S("SupportConfig")}: {b.Configuration ?? "—"} {b.ConfigVersion}".TrimEnd());
            sb.AppendLine($"- {Txt.S("SupportPlatform")}: {(b.Platform == null ? "—" : b.Platform + (b.PlatformBits > 0 ? ", " + Txt.F("SupportBits", b.PlatformBits) : ""))}").AppendLine();
            sb.AppendLine("## " + Txt.S("SupportSteps"));
            if (!string.IsNullOrEmpty(i.Progress)) sb.AppendLine(i.Progress).AppendLine();
            sb.AppendLine($"| № | {Txt.S("UiStepColumn")} | {Txt.S("UiStatusColumn")} | {Txt.S("SupportDuration")} |").AppendLine("|---|---|---|---|");
            for (var n = 0; n < i.Steps.Count; n++)
            {
                var st = i.Steps[n];
                var status = Txt.S("UiStep_" + st.Status) + (string.IsNullOrEmpty(st.Detail) ? "" : " — " + st.Detail);
                var took = st.Duration.HasValue ? Txt.F("SupportSeconds", st.Duration.Value.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)) : "—";
                sb.AppendLine($"| {n + 1} | {Cell(st.Title)} | {Cell(status)} | {took} |");
            }
            sb.AppendLine();
            if (i.FailedStep > 0)
            {
                sb.AppendLine("## " + Txt.S("SupportStopped"));
                sb.AppendLine(Txt.F("UiRunStopped", i.FailedStep, i.FailedTitle, i.Error));
                if (!string.IsNullOrEmpty(i.Hint)) sb.AppendLine(Txt.S("WhatToDo") + " " + i.Hint);
                sb.AppendLine();
            }
            sb.AppendLine("## " + Txt.S("SupportLog")).AppendLine("```text").AppendLine((i.Log ?? "").TrimEnd()).AppendLine("```");
            return Anonymize(sb.ToString(), b.Organizations);
        }
    }

    /// <summary>
    /// Подключение базы 1С: перенос setup-spike.ps1 без потерь (находки known-issues 1–10 — см. журнал задачи).
    /// Каждый шаг: проверить → сделать → перепроверить. Повторный запуск ничего не ломает и продолжает с упавшего шага.
    /// </summary>
    public sealed class Onboarding
    {
        public const string BilemUser = "bilem";
        public const string BilemFullName = "Bilem (ИИ-помощник)";
        public static readonly Regex SlugRx = new Regex("^[a-z0-9_]{1,40}$");

        public List<Step> Steps { get; } = new List<Step>();
        public event Action<Step> StepChanged;
        /// <summary>Сколько шагов будет всего (для «Шаг N из M»); 0 — заранее неизвестно, полосы в окне нет.</summary>
        public int Planned { get; private set; }
        public static readonly string[] SetupSteps = { "admin", "base", "platform", "connect", "user", "odata", "iis", "publish", "verify" };
        /// <summary>Что случилось и что делать — последняя ошибка запуска (после отката на Apache значима только она).</summary>
        public string FailMessage { get; private set; }
        public string FailHint { get; private set; }
        public RunFacts Facts { get; } = new RunFacts();

        private Step _cur;

        private void Begin(string id)
        {
            _cur = new Step { Id = id, Title = Txt.S("Step_" + id), Status = StepStatus.Running, StartedAt = DateTime.Now };
            Steps.Add(_cur);
            Log.Info(Txt.F("StepHeader", Steps.Count, _cur.Title));
            StepChanged?.Invoke(_cur);
        }

        private void End(StepStatus st, string detail = null)
        {
            _cur.Status = st;
            _cur.Detail = detail;
            _cur.Duration = DateTime.Now - _cur.StartedAt;
            StepChanged?.Invoke(_cur);
            SaveState();
        }

        private string _stateSlug;
        private void SaveState()
        {
            if (_stateSlug == null) return;
            try
            {
                Paths.Ensure();
                var s = new JObject { ["slug"] = _stateSlug, ["time"] = DateTime.Now, ["steps"] = JArray.FromObject(Steps.Select(x => new { x.Id, Status = x.Status.ToString() })) };
                File.WriteAllText(Paths.StateFile(_stateSlug), s.ToString(Formatting.Indented));
            }
            catch { }
        }

        public static bool IsAdmin()
        {
            using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        // ---------------- Диагностика ----------------

        /// <summary>Диагностика и план, ничего не меняет.</summary>
        public bool Diag(SetupOptions o) => Run(o, apply: false);

        /// <summary>Подключить базу: пользователь bilem, состав OData, публикация только на 127.0.0.1, проверки.</summary>
        public bool Setup(SetupOptions o) { Planned = SetupSteps.Length; return Run(o, apply: true); }

        private bool Run(SetupOptions o, bool apply)
        {
            try
            {
                Log.Info(Txt.F(apply ? "ModeApply" : "ModeDiag", Environment.OSVersion.Version, Environment.Is64BitProcess ? 64 : 32));

                // 0. Права администратора Windows
                Begin("admin");
                if (!IsAdmin()) { End(StepStatus.Fail); return Fail(Txt.S("NeedAdmin"), Txt.S("HintRunAsAdmin")); }
                End(StepStatus.Ok);

                // 1. База
                Begin("base");
                if (string.IsNullOrEmpty(o.BasePath) || !File.Exists(Path.Combine(o.BasePath, "1Cv8.1CD")))
                { End(StepStatus.Fail); return Fail(Txt.F("NoBaseFile", o.BasePath), Txt.S("HintBaseFolder")); }
                var basePath = Path.GetFullPath(o.BasePath).TrimEnd('\\');
                var slug = string.IsNullOrEmpty(o.Slug) ? BaseDiscovery.SlugFromPath(basePath) : o.Slug.ToLowerInvariant();
                if (!SlugRx.IsMatch(slug)) { End(StepStatus.Fail); return Fail(Txt.F("BadSlug", slug), Txt.S("HintSlug")); }
                _stateSlug = slug;
                Facts.Name = slug;
                var cfg = AgentConfig.Load();
                var existing = cfg.Find(slug);
                if (existing != null && !string.Equals(existing.Path.TrimEnd('\\'), basePath, StringComparison.OrdinalIgnoreCase))
                { End(StepStatus.Fail); return Fail(Txt.F("SlugTaken", slug, existing.Path), Txt.S("HintSlugOther")); }
                var pub = "bilem_" + slug;
                var pool = "Bilem_" + slug;
                ReportPrevious(slug);
                Log.Ok(Txt.F("BaseFound", basePath, slug, pub, pool));
                End(StepStatus.Ok, slug);

                // 2. Платформа и COM-коннектор
                Begin("platform");
                // Все установки — в журнал, с причиной, если не годится (часть K): учебная, без COM, не 8.3, для пользователя
                var survey = Platform.Survey();
                foreach (var s in survey) Log.Info(s.Line());
                var found = survey.Where(s => s.Usable).Select(s => s.ToPlatform()).ToList();
                if (found.Count == 0) { End(StepStatus.Fail); return Fail(Platform.Explain(survey), Platform.ExplainHint(survey)); }
                var plat = Platform.Choose(found, o.PlatformVersion);
                if (plat == null) { End(StepStatus.Fail); return Fail(Txt.F("PlatformNotFound", o.PlatformVersion), Txt.S("HintInstallPlatform")); }
                Facts.Platform = plat.Version.ToString();
                Facts.PlatformBits = plat.Bits;
                Log.Ok(Txt.F("PlatformChosen", plat, Platform.MaskProfile(plat.Bin)));
                if (plat.PerUser) Log.Warn(Txt.S("PlatformPerUser"));
                var com = Platform.ComProblem(plat);
                if (com.Length > 0)
                {
                    // Зарегистрирован коннектор другой платформы — им могут пользоваться обмены и обработки: только с «да» человека
                    var inUse = Platform.ComInUse(plat);
                    if (!apply) { Log.Plan(Txt.F("PlanRegisterCom", com, plat.ComDll)); if (inUse != null) Log.Plan(Txt.F("ComAsk", inUse, plat.Version)); End(StepStatus.Warn, com); return PlanDone(); }
                    if (inUse != null && !o.AllowComRegister) { End(StepStatus.Fail); return Fail(Txt.F("ComAsk", inUse, plat.Version), Txt.S("HintComAsk")); }
                    Log.Warn(Txt.F("RegisteringCom", com));
                    Platform.RememberCom(cfg, plat);
                    cfg.Save();
                    Platform.RegisterCom(plat);
                    com = Platform.ComProblem(plat);
                    if (com.Length > 0) { End(StepStatus.Fail); return Fail(Txt.F("ComRegisterFailed", com), Txt.F("HintRegsvr", plat.ComDll)); }
                    if (inUse != null) Log.Ok(Txt.F("ComReregistered", inUse, plat.ComDll));
                }
                Log.Ok(Txt.S("ComOk"));
                End(StepStatus.Ok, plat.ToString());

                // 3. Вход в базу и конфигурация
                Begin("connect");
                var client = new ComClient(plat);
                var conn = ComClient.FileConnection(basePath, o.AdminUser, o.AdminPassword);
                var r1 = client.Run(conn, new ComOp { Op = "inspect" }, new ComOp { Op = "userInfo", User = BilemUser });
                var info = r1[0];
                var userInfo = r1[1];
                var cfgName = (string)info["name"];
                var profile = Profiles.For(cfgName);
                Facts.Configuration = (string)info["synonym"] ?? cfgName;
                Facts.ConfigVersion = (string)info["version"];
                Log.Ok(Txt.F("ConfigInfo", (string)info["synonym"], cfgName, (string)info["version"]));
                Log.Info(Txt.F("BspInfo", (bool)info["hasBsp"] ? Txt.S("Yes") : Txt.S("No")));
                if (!profile.Tested) Log.Warn(Txt.F("ProfileUntested", cfgName));
                End(StepStatus.Ok, (string)info["version"]);

                var b = existing ?? new BaseConfig();
                b.Slug = slug; b.Path = basePath; b.Configuration = cfgName; b.Synonym = (string)info["synonym"]; b.Version = (string)info["version"];
                b.HasBsp = (bool)info["hasBsp"]; b.PlatformVersion = plat.Version.ToString(); b.PlatformBits = plat.Bits;
                b.Publication = pub; b.Pool = pool; b.OData = $"http://127.0.0.1/{pub}/odata/standard.odata"; b.User = BilemUser;
                b.SecretFile = Paths.SecretFile(slug);

                // 4. Пользователь bilem, 5. Состав OData — одним подключением
                Begin("user");
                var userExists = (bool)userInfo["exists"];
                var haveSecret = File.Exists(b.SecretFile);
                var extraRoles = new List<string>();
                if (userExists)
                {
                    var have = ((JArray)userInfo["roles"]).Select(x => (string)x).ToList();
                    // Роли, добавленные «Доступом» и для служебных объектов, — не «лишние»
                    var expected = profile.Roles.Concat(b.ExtraRoles ?? new List<string>()).ToList();
                    var missing = expected.Except(have).ToList();
                    var extra = have.Except(expected).ToList();
                    Log.Write(missing.Count == 0 ? LogLevel.Info : LogLevel.Warn, Txt.F("UserRolesNow", BilemUser, have.Count, string.Join(", ", have)));
                    if (missing.Count > 0) Log.Warn(Txt.F("UserRolesMissing", string.Join(", ", missing)));
                    // «Лишние» — только после подбора ролей для служебных объектов: на новом компьютере config.json пуст,
                    // и роли, которые агент выдал bilem раньше, иначе выглядели бы чужими (сервер 19.10)
                    extraRoles = extra;
                    if (!apply && extra.Count > 0) Log.Warn(Txt.F("UserRolesExtra", string.Join(", ", extra)));
                }
                var newPassword = !userExists || !haveSecret || o.ResetPassword;
                if (!apply)
                {
                    Log.Plan(Txt.F(userExists ? "PlanUserUpdate" : "PlanUserCreate", BilemUser, string.Join(", ", profile.Roles)));
                    if (newPassword) Log.Plan(Txt.F("PlanUserPassword", b.SecretFile));
                    if (b.HasBsp) Log.Plan(Txt.S("PlanBspLink"));
                    End(StepStatus.Skipped);
                    Begin("odata");
                    Log.Plan(Txt.F("PlanOData", profile.ODataObjects.Length));
                    End(StepStatus.Skipped);
                }
                else
                {
                    string pwd = null, pwdProtected = null;
                    if (newPassword)
                    {
                        pwd = Secrets.RandomPassword();
                        // Шифруем до записи пользователя: если DPAPI упадёт, пароль bilem в базе не сменится впустую (known-issues 5)
                        pwdProtected = Secrets.Protect(pwd);
                    }
                    // Повторная настройка не сбрасывает «Доступ»: роли записи и выбранный состав чтения сохраняются
                    var wantRoles = profile.Roles.Concat(b.ExtraRoles ?? new List<string>()).Distinct().ToList();
                    // Служебные объекты (e-mail контрагента, данные для доверенности) — роль чтения подбираем, если ролей профиля мало
                    // Запись по умолчанию (счёт, акт сверки, доверенность, контрагенты) — самой узкой ролью; роли нет — не расширяем, пишем в журнал
                    var writeWant = Access.DefaultWrite.Where(profile.CatalogObjects.Contains).Concat(b.Write ?? new List<string>()).Distinct().ToList();
                    // Чтение по умолчанию для новых инструментов (ГТД по импорту, #104) — и при повторной настройке, если базе его ещё не предлагали
                    var seenRead = b.ReadDefaults ?? new List<string>();
                    var readWant = Access.DefaultRead.Where(x => profile.CatalogObjects.Contains(x) && !seenRead.Contains(x)).ToList();
                    var serviceRoles = ServiceRoles(client, conn, profile, wantRoles, writeWant, readWant, out var writeOk, out var readOk);
                    wantRoles = wantRoles.Concat(serviceRoles).Distinct().ToList();
                    var reallyExtra = extraRoles.Except(serviceRoles).ToList();
                    if (reallyExtra.Count > 0) Log.Warn(Txt.F("UserRolesExtra", string.Join(", ", reallyExtra)));
                    b.ExtraRoles = (b.ExtraRoles ?? new List<string>()).Concat(serviceRoles).Distinct().ToList();
                    // Объекты записи — и в чтении ИИ (запись без чтения невозможна), состав OData проверим ниже
                    b.Write = writeOk;
                    if (b.Read != null) b.Read = b.Read.Concat(writeOk).Concat(readOk).Distinct().ToList();
                    if (writeOk.Count > 0) Log.Ok(Txt.F("WriteDefaultOn", string.Join(", ", writeOk)));
                    if (readOk.Count > 0) Log.Ok(Txt.F("ReadDefaultOn", string.Join(", ", readOk)));
                    var wantOData = (b.Read ?? profile.ODataObjects.Concat(readOk).ToList()).Concat(Profiles.ServiceODataObjects).Distinct().ToList();
                    var r2 = client.Run(conn,
                        new ComOp { Op = "ensureUser", User = BilemUser, FullName = BilemFullName, Password = pwd, Roles = wantRoles },
                        b.Read != null ? new ComOp { Op = "setOData", Objects = wantOData } : new ComOp { Op = "ensureOData", Objects = wantOData },
                        new ComOp { Op = "dataFlags", Objects = wantOData },
                        new ComOp { Op = "metaCatalog", Objects = profile.CatalogObjects.ToList() },
                        new ComOp { Op = "orgAddresses" },
                        new ComOp { Op = "orgSigners" });
                    pwd = null;
                    if (pwdProtected != null)
                    {
                        Directory.CreateDirectory(Paths.SecretsDir);
                        File.WriteAllText(b.SecretFile, pwdProtected);
                        Secrets.RestrictToAdmins(b.SecretFile);
                    }
                    var u = r2[0];
                    foreach (var m in (JArray)u["missingRoles"]) Log.Warn(Txt.F("RoleNotInConfig", (string)m));
                    b.Roles = ((JArray)u["rolesAfter"]).Select(x => (string)x).ToList();
                    b.WriteDepsVersion = Access.WriteDepsVersion;
                    Log.Ok(Txt.F((bool)u["created"] ? "UserCreated" : ((bool)u["written"] ? "UserUpdated" : "UserUnchanged"), BilemUser, string.Join(", ", b.Roles)));
                    if (pwdProtected != null) Log.Ok(Txt.F("UserPasswordSaved", b.SecretFile));
                    if ((bool)u["bspLinked"]) Log.Ok(Txt.S("BspLinked"));
                    End(StepStatus.Ok, string.Join(", ", b.Roles));

                    Begin("odata");
                    var od = r2[1];
                    foreach (var m in ((JArray)od["missing"]).Select(x => (string)x).Where(x => !Access.DefaultRead.Contains(x))) Log.Info(Txt.F("ODataNotInConfig", m));
                    if (b.Read != null)
                    {
                        var keepRead = b.Read;
                        b.ODataObjects = ((JArray)od["set"]).Select(x => (string)x).ToList();
                        b.Read = b.ODataObjects.Where(x => !Profiles.IsService(x) || keepRead.Contains(x)).ToList();
                        Log.Ok(Txt.F("AccessODataKept", b.ODataObjects.Count));
                    }
                    else
                    {
                        var present = ((JArray)od["added"]).Concat((JArray)od["already"]).Select(x => (string)x).ToList();
                        b.ODataObjects = profile.ODataObjects.Concat(readOk).Concat(Profiles.ServiceODataObjects).Where(present.Contains).Distinct().ToList();
                        Log.Ok(Txt.F("ODataComposition", ((JArray)od["added"]).Count, ((JArray)od["already"]).Count, (int)od["total"]));
                    }
                    b.Write = (b.Write ?? new List<string>()).Where(b.ODataObjects.Contains).ToList();
                    b.WriteInOneC = b.Write.ToList();
                    Access.MarkReadDefaults(b);
                    b.Catalog = Access.FromMeta(profile, r2[3]);
                    // Адрес поставщика для счёта — сразу при подключении: новая база печатается с адресом из 1С
                    b.Print = b.Print ?? new Print.PrintSettings();
                    b.Print.Addresses = ((JObject)r2[4]["addresses"]).Properties().ToDictionary(p => p.Name, p => (string)p.Value);
                    b.Print.Signers = Print.OrgSigner.Parse((JObject)r2[5]["signers"]);
                    Facts.Organizations = b.Print.Addresses.Keys.Concat(b.Print.Signers.Keys).Distinct().ToList();
                    Log.Ok(Txt.F("PrintDetailsLoaded", b.Print.Addresses.Count));
                    Log.Ok(Txt.F("AccessCatalogLoaded", b.Catalog.Sections.Count, b.Catalog.Items.Count));
                    var flags = (JObject)r2[2]["flags"];
                    foreach (var e in (JObject)r2[2]["errors"]) Log.Warn(Txt.F("DataFlagError", e.Key, (string)e.Value));
                    b.NonEmpty = flags.Properties().Where(p => p.Value.Type == JTokenType.Boolean && (bool)p.Value).Select(p => p.Name).ToList();
                    Log.Info(Txt.F("DataFlags", b.NonEmpty.Count, flags.Count));
                    End(StepStatus.Ok, b.ODataObjects.Count.ToString());
                }

                // 6. Веб-сервер (часть J): разведка машины, выбор без вопросов — IIS рядом с чужим, иначе свой Apache
                Begin("iis");
                var det = Web.WebDetect.Run(plat);
                Log.Info(det.Line());
                var mode = !string.IsNullOrEmpty(o.WebServer) ? o.WebServer : (cfg.WebServerMode ?? Web.WebChoice.ModeAuto);
                var auto = string.Equals(mode, Web.WebChoice.ModeAuto, StringComparison.OrdinalIgnoreCase);
                // Уже подключённая база остаётся на своём веб-сервере (J8), если сервер не задан явно
                var kind = existing != null && string.IsNullOrEmpty(o.WebServer) ? Web.WebServerKind.Of(existing) : Web.WebChoice.Decide(det, mode);
                var dc = WinInfo.IsDomainController();
                if (dc) Log.Warn(Txt.S("DcWarning"));
                if (kind == Web.WebServerKind.Iis && !Iis.Installed && dc && apply && !o.AllowDomainController)
                {
                    // IIS на контроллер домена без согласия не ставим: в «Авто» — свой Apache, иначе — как раньше, отказ
                    if (!auto) { End(StepStatus.Fail); return Fail(Txt.S("DcNoIis"), Txt.S("HintDc")); }
                    Log.Warn(Txt.S("J6DcApache"));
                    kind = Web.WebServerKind.Apache;
                }
                if (!apply)
                {
                    Log.Plan(Txt.F("PlanWebServer", WebName(kind)));
                    End(StepStatus.Skipped);
                    Begin("publish");
                    Log.Plan(Txt.F("PlanPublishWeb", pub, WebName(kind), plat.Bits));
                    End(StepStatus.Skipped);
                    return PlanDone();
                }
                var web = Publisher(kind);
                try { web.EnsureInstalled(plat, o.EnableIis || kind == Web.WebServerKind.Apache); }
                catch (AgentException e) when (kind == Web.WebServerKind.Iis && auto)
                {
                    // dism не включил IIS (нет источника компонентов, политика) — свой Apache (J6)
                    Log.Warn(Txt.F("J6DismApache", e.Message));
                    kind = Web.WebServerKind.Apache;
                    web = Publisher(kind);
                    web.EnsureInstalled(plat, true);
                }
                End(StepStatus.Ok, WebName(kind));

                // 7. Публикация (только 127.0.0.1)
                Begin("publish");
                var spec = new Web.PublishSpec { Slug = slug, Publication = pub, Pool = pool, BasePath = basePath, Platform = plat };
                // Веб-сервер базы сменили явно (поддержка: --web / «Сервис» → «Веб-сервер») — прежнюю публикацию убираем
                if (existing != null && Web.WebServerKind.Of(existing) != kind) Publisher(Web.WebServerKind.Of(existing)).Unpublish(existing);
                // База в профиле пользователя (Документы) — служебная учётка веб-сервера её не видит без прав: предупреждаем, права выдаём (J6)
                if (basePath.IndexOf("\\Users\\", StringComparison.OrdinalIgnoreCase) >= 0) Log.Warn(Txt.S("J6BaseInProfile"));
                web.Publish(spec);
                b.WebServer = kind;
                b.OData = web.BaseUrl(spec);
                b.SetupAt = DateTime.Now;
                // До итога проверок база инструментам не видна — и если настройка оборвётся на них
                b.LastCheckOk = false;
                b.LastCheckError = Txt.S("CheckPending");
                cfg.Upsert(b);
                cfg.Save();
                End(StepStatus.Ok, pub + " · " + WebName(kind));

                // 8. Проверки; IIS упал на модуле 1С — сам откат на свой Apache и проверка заново (J3, J5)
                var ok = VerifyStep(cfg, b, out var vr);
                // BILEM_SIMULATE=iis_crash — ветка отката проверяется и на машине, где IIS работает
                var reason = ok && !Web.WebSim.On("iis_crash") ? null : Web.WebChoice.FallbackReason(kind, mode, vr?.MetadataCode ?? -1, vr?.Crash);
                if (reason == null) return ok;
                Planned++;
                Begin("apache_fallback");
                Log.Warn(Txt.S(reason));
                web.Unpublish(b);
                var ap = Publisher(Web.WebServerKind.Apache);
                ap.EnsureInstalled(plat, true);
                ap.Publish(spec);
                b.WebServer = Web.WebServerKind.Apache;
                b.OData = ap.BaseUrl(spec);
                cfg.Upsert(b);
                cfg.Save();
                Log.Ok(Txt.S("J6Switched"));
                End(StepStatus.Ok, WebName(Web.WebServerKind.Apache));
                return VerifyStep(cfg, b, out _);
            }
            catch (AgentException e)
            {
                if (_cur != null && _cur.Status == StepStatus.Running) End(StepStatus.Fail, e.Message);
                return Fail(e.Message, e.Hint);
            }
            catch (Exception e)
            {
                if (_cur != null && _cur.Status == StepStatus.Running) End(StepStatus.Fail, e.Message);
                return Fail(Txt.F("Unexpected", e.GetType().Name, e.Message), Txt.S("HintSendLog"));
            }
        }

        private bool VerifyStep(AgentConfig cfg, BaseConfig b) => VerifyStep(cfg, b, out _);

        private bool VerifyStep(AgentConfig cfg, BaseConfig b, out VerifyResult result)
        {
            result = null;
            Begin("verify");
            Health.Resume(b.Slug);
            void Record(bool ok, string reason, string warning = null)
            {
                b.VerifiedAt = DateTime.Now;
                b.LastCheckOk = ok;
                b.LastCheckError = ok ? null : RunLog.Short(RunLog.Mask(reason), 200);
                b.LastCheckWarning = warning;
                cfg.Upsert(b);
                cfg.Save();
            }
            var pwd = File.Exists(b.SecretFile) ? Secrets.ReadSecretFile(b.SecretFile) : null;
            if (pwd == null)
            {
                var noSecret = Txt.F("NoSecret", b.SecretFile);
                Record(false, noSecret);
                End(StepStatus.Fail);
                return Fail(noSecret, Txt.S("HintResetPassword"));
            }
            VerifyResult vr;
            try { vr = Verifier.Run(b, pwd); }
            catch (Exception e) { Record(false, e.Message); throw; }
            result = vr;
            if (vr.WriteDenied) b.WriteDeniedAt = DateTime.Now;
            Record(vr.Ok, vr.Reason, vr.Warning);
            if (!vr.Ok)
            {
                var why = Txt.F("ChecksFailedReason", vr.Failures, vr.Reason);
                End(StepStatus.Fail, RunLog.Short(RunLog.Mask(vr.Reason), 160));
                return Fail(why, vr.Hint);
            }
            if (vr.Warning != null) End(StepStatus.Warn, vr.Warning);
            else End(StepStatus.Ok, Txt.F("VerifyShort", vr.ReadOk, vr.ReadTotal));
            var writes = b.WriteInOneC?.Count ?? 0;
            Log.Ok(writes > 0 ? Txt.F("DoneWithWrite", b.Slug, b.OData, writes) : Txt.F("Done", b.Slug, b.OData));
            return true;
        }

        // ---------------- Проверка ----------------

        /// <summary>Проверки уже подключённой базы. С логином администратора — ещё и роли bilem по COM.</summary>
        public bool Verify(string slug, string adminUser = null, string adminPassword = null)
        {
            try
            {
                var cfg = AgentConfig.Load();
                var bases = string.IsNullOrEmpty(slug) ? cfg.Bases.ToList() : new[] { cfg.Find(slug) }.Where(x => x != null).ToList();
                if (bases.Count == 0) return Fail(string.IsNullOrEmpty(slug) ? Txt.S("NoBases") : Txt.F("NoSuchBase", slug), Txt.S("HintSetupFirst"));
                var ok = true;
                foreach (var b in bases)
                {
                    _stateSlug = null;
                    var known = RunFacts.From(b);
                    Facts.Name = known.Name; Facts.Configuration = known.Configuration; Facts.ConfigVersion = known.ConfigVersion;
                    Facts.Platform = known.Platform; Facts.PlatformBits = known.PlatformBits; Facts.Organizations = known.Organizations;
                    Log.Info(Txt.F("VerifyBase", b.Slug, b.DisplayName));
                    if (!string.IsNullOrEmpty(adminUser))
                    {
                        Begin("roles");
                        var plat = Platform.Choose(Platform.Find(), b.PlatformVersion) ?? Platform.Choose(Platform.Find());
                        var ui = new ComClient(plat).Run(ComClient.FileConnection(b.Path, adminUser, adminPassword), new ComOp { Op = "userInfo", User = BilemUser })[0];
                        var have = (bool)ui["exists"] ? ((JArray)ui["roles"]).Select(x => (string)x).ToList() : new List<string>();
                        var want = ExpectedRoles(b);
                        var same = have.Count == want.Count && !want.Except(have).Any();
                        Log.Write(same ? LogLevel.Ok : LogLevel.Fail, Txt.F("UserRolesNow", BilemUser, have.Count, string.Join(", ", have)));
                        End(same ? StepStatus.Ok : StepStatus.Fail);
                        if (!same) ok = false;
                    }
                    ok &= VerifyStep(cfg, b);
                }
                return ok;
            }
            catch (AgentException e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail, e.Message); return Fail(e.Message, e.Hint); }
            catch (Exception e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail, e.Message); return Fail(Txt.F("Unexpected", e.GetType().Name, e.Message), Txt.S("HintSendLog")); }
        }

        // ---------------- Доступ ----------------

        /// <summary>
        /// «Доступ» → «Применить», слой 1С: разделы из подсистем, роли bilem (подбор по ПравоДоступа), состав OData — ровно выбранное
        /// чтение, затем автоматическая проверка. Слой MCP (Read/Write) уже сохранён окном. Проведения и удаления в коде нет.
        /// </summary>
        /// <param name="addDefaultRead">«Обновить права Bilem»: добавить чтение по умолчанию (Access.DefaultRead), которое базе ещё не
        /// предлагали, — по свежему каталогу из 1С (старый каталог про новые объекты не знает); нет объекта в конфигурации — молча.</param>
        public bool ApplyAccess(string slug, string adminUser, string adminPassword, ICollection<string> read, ICollection<string> write,
            bool addDefaultRead = false)
        {
            try
            {
                _stateSlug = null;
                var cfg = AgentConfig.Load();
                var b = cfg.Find(slug);
                if (b == null) return Fail(Txt.F("NoSuchBase", slug), Txt.S("HintList"));
                var profile = Profiles.For(b.Configuration);
                var seenRead = b.ReadDefaults ?? new List<string>();
                var defaultRead = addDefaultRead
                    ? Access.DefaultRead.Where(x => profile.CatalogObjects.Contains(x) && !seenRead.Contains(x) && !read.Contains(x) && !profile.ODataObjects.Contains(x)).ToList()
                    : new List<string>();

                Begin("access_connect");
                var plat = Platform.Choose(Platform.Find(), b.PlatformVersion) ?? Platform.Choose(Platform.Find());
                if (plat == null) { End(StepStatus.Fail); return Fail(Txt.S("NoPlatform"), Txt.S("HintInstallPlatform")); }
                var client = new ComClient(plat);
                var conn = ComClient.FileConnection(b.Path, adminUser, adminPassword);
                // Объекты состава профиля читают роли профиля; роль чтения подбираем только для остальных
                var needRead = read.Where(x => !profile.ODataObjects.Contains(x)).ToList();
                var needService = Profiles.ServiceODataObjects.Where(x => !profile.ODataObjects.Contains(x) && !needRead.Contains(x)).ToList();
                var r1 = client.Run(conn,
                    new ComOp { Op = "metaCatalog", Objects = profile.CatalogObjects.ToList() },
                    new ComOp { Op = "rightsMap", Objects = needRead.Concat(needService).Concat(defaultRead).Concat(write).Concat(Access.DependencyObjects(write)).Distinct().ToList(), Scope = profile.CatalogObjects.ToList() },
                    new ComOp { Op = "listRoles" });
                b.Catalog = Access.FromMeta(profile, r1[0]);
                // Чтение по умолчанию — только то, что есть в конфигурации; остальное пропускаем без строки в журнале
                defaultRead = defaultRead.Where(x => b.Catalog.Find(x) != null).ToList();
                if (defaultRead.Count > 0)
                {
                    read = read.Concat(defaultRead).Distinct().ToList();
                    needRead.AddRange(defaultRead);
                    Log.Ok(Txt.F("ReadDefaultOn", string.Join(", ", defaultRead.Select(b.Catalog.TitleOf))));
                }
                Log.Ok(Txt.F("AccessCatalogLoaded", b.Catalog.Sections.Count, b.Catalog.Items.Count));
                End(StepStatus.Ok, Txt.F("AccessCatalogShort", b.Catalog.Sections.Count));

                Begin("access_roles");
                var allRoles = new HashSet<string>(((JArray)r1[2]["roles"]).Select(x => (string)x["name"]));
                var baseRoles = profile.Roles.Where(allRoles.Contains).ToList();
                var plan = Access.PlanRoles(profile, baseRoles, needRead.Concat(needService), write, r1[1]);
                // Служебного объекта нет в конфигурации или роли на него нет — не ошибка «Доступа», агент без него обойдётся
                foreach (var s in plan.NoRole.Where(needService.Contains).ToList()) { plan.NoRole.Remove(s); Log.Info(Txt.F("ServiceNoRole", s)); }
                // Чтение по умолчанию без подходящей роли — не включаем и не валим «Обновить права»
                foreach (var s in plan.NoRole.Where(defaultRead.Contains).ToList()) { plan.NoRole.Remove(s); read = read.Where(x => x != s).ToList(); Log.Info(Txt.F("ServiceNoRole", s)); }
                if (plan.NoRole.Count > 0)
                {
                    End(StepStatus.Fail);
                    return Fail(Txt.F("AccessNoRole", string.Join(", ", plan.NoRole.Select(b.Catalog.TitleOf))), Txt.S("HintAccessNoRole"));
                }
                foreach (var kv in plan.Why) Log.Info(Txt.F("AccessRoleFor", kv.Value, b.Catalog.TitleOf(kv.Key)));
                foreach (var d in plan.DepMissing) Log.Warn(Txt.F("WriteDepNoRole", d));
                var before = b.Roles ?? new List<string>();
                var added = plan.Roles.Except(before).ToList();
                var removed = before.Except(plan.Roles).ToList();
                var u = client.Run(conn, new ComOp { Op = "ensureUser", User = BilemUser, FullName = BilemFullName, Roles = plan.Roles })[0];
                b.Roles = ((JArray)u["rolesAfter"]).Select(x => (string)x).ToList();
                b.ExtraRoles = plan.Extra.Distinct().ToList();
                b.WriteDepsVersion = Access.WriteDepsVersion;
                if (added.Count > 0) Log.Ok(Txt.F("AccessRolesAdded", string.Join(", ", added)));
                if (removed.Count > 0) Log.Ok(Txt.F("AccessRolesRemoved", string.Join(", ", removed)));
                if (added.Count + removed.Count == 0) Log.Ok(Txt.S("AccessRolesSame"));
                End(StepStatus.Ok, string.Join(", ", b.Roles));

                Begin("access_odata");
                var r2 = client.Run(conn,
                    new ComOp { Op = "setOData", Objects = read.Concat(Profiles.ServiceODataObjects).Distinct().ToList() },
                    new ComOp { Op = "dataFlags", Objects = read.ToList() });
                var set = ((JArray)r2[0]["set"]).Select(x => (string)x).ToList();
                var wasOData = b.ODataObjects ?? new List<string>();
                b.ODataObjects = set;
                // Служебный объект, включённый на «Доступе» (Физические лица), — остаётся в чтении ИИ
                b.Read = set.Where(x => !Profiles.IsService(x) || read.Contains(x)).ToList();
                b.Write = write.Where(set.Contains).ToList();
                b.WriteInOneC = b.Write.ToList();
                Access.MarkReadDefaults(b);
                var flags = (JObject)r2[1]["flags"];
                b.NonEmpty = flags.Properties().Where(p => p.Value.Type == JTokenType.Boolean && (bool)p.Value).Select(p => p.Name).ToList();
                Log.Ok(Txt.F("AccessODataSet", set.Count, set.Except(wasOData).Count(), wasOData.Except(set).Count()));
                cfg.Upsert(b);
                cfg.Save();
                End(StepStatus.Ok, set.Count.ToString());

                return VerifyStep(cfg, b);
            }
            catch (AgentException e)
            {
                if (_cur != null && _cur.Status == StepStatus.Running) End(StepStatus.Fail, e.Message);
                return Fail(e.Message, e.Hint);
            }
            catch (Exception e)
            {
                if (_cur != null && _cur.Status == StepStatus.Running) End(StepStatus.Fail, e.Message);
                return Fail(Txt.F("Unexpected", e.GetType().Name, e.Message), Txt.S("HintSendLog"));
            }
        }

        /// <summary>Только разделы из подсистем 1С (без изменений в базе) — для баз, подключённых до v0.2.</summary>
        public bool LoadCatalog(string slug, string adminUser, string adminPassword)
        {
            try
            {
                _stateSlug = null;
                var cfg = AgentConfig.Load();
                var b = cfg.Find(slug);
                if (b == null) return Fail(Txt.F("NoSuchBase", slug), Txt.S("HintList"));
                var profile = Profiles.For(b.Configuration);
                Begin("access_connect");
                var plat = Platform.Choose(Platform.Find(), b.PlatformVersion) ?? Platform.Choose(Platform.Find());
                if (plat == null) { End(StepStatus.Fail); return Fail(Txt.S("NoPlatform"), Txt.S("HintInstallPlatform")); }
                var r = new ComClient(plat).Run(ComClient.FileConnection(b.Path, adminUser, adminPassword),
                    new ComOp { Op = "metaCatalog", Objects = profile.CatalogObjects.ToList() });
                b.Catalog = Access.FromMeta(profile, r[0]);
                cfg.Upsert(b);
                cfg.Save();
                Log.Ok(Txt.F("AccessCatalogLoaded", b.Catalog.Sections.Count, b.Catalog.Items.Count));
                End(StepStatus.Ok, Txt.F("AccessCatalogShort", b.Catalog.Sections.Count));
                return true;
            }
            catch (AgentException e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail); return Fail(e.Message, e.Hint); }
            catch (Exception e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail); return Fail(Txt.F("Unexpected", e.GetType().Name, e.Message), Txt.S("HintSendLog")); }
        }

        /// <summary>«Реквизиты из 1С…» для печатных форм: юридические адреса организаций (вход администратора, в базе ничего не меняется).</summary>
        public bool LoadPrintDetails(string slug, string adminUser, string adminPassword)
        {
            try
            {
                _stateSlug = null;
                var cfg = AgentConfig.Load();
                var b = cfg.Find(slug);
                if (b == null) return Fail(Txt.F("NoSuchBase", slug), Txt.S("HintList"));
                Begin("print_details");
                var plat = Platform.Choose(Platform.Find(), b.PlatformVersion) ?? Platform.Choose(Platform.Find());
                if (plat == null) { End(StepStatus.Fail); return Fail(Txt.S("NoPlatform"), Txt.S("HintInstallPlatform")); }
                var r = new ComClient(plat).Run(ComClient.FileConnection(b.Path, adminUser, adminPassword), new ComOp { Op = "orgAddresses" }, new ComOp { Op = "orgSigners" });
                b.Print = b.Print ?? new Print.PrintSettings();
                b.Print.Addresses = ((JObject)r[0]["addresses"]).Properties().ToDictionary(p => p.Name, p => (string)p.Value);
                b.Print.Signers = Print.OrgSigner.Parse((JObject)r[1]["signers"]);
                cfg.Upsert(b);
                cfg.Save();
                Log.Ok(Txt.F("PrintDetailsLoaded", b.Print.Addresses.Count));
                End(StepStatus.Ok, b.Print.Addresses.Count.ToString());
                return true;
            }
            catch (AgentException e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail); return Fail(e.Message, e.Hint); }
            catch (Exception e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail); return Fail(Txt.F("Unexpected", e.GetType().Name, e.Message), Txt.S("HintSendLog")); }
        }

        /// <summary>
        /// Роли для чтения служебных объектов и чтения по умолчанию (Access.DefaultRead), которых не дают роли профиля
        /// (нет объекта или роли — пропускаем: служебные — в журнал, чтение по умолчанию — молча).
        /// </summary>
        private static List<string> ServiceRoles(ComClient client, string conn, ConfigProfile profile, IEnumerable<string> have,
            IList<string> needWrite, IList<string> needDefaultRead, out List<string> writeOk, out List<string> readOk)
        {
            var need = Profiles.ServiceODataObjects.Where(x => !profile.ODataObjects.Contains(x)).ToList();
            var needRead = needDefaultRead.Where(x => !profile.ODataObjects.Contains(x) && !need.Contains(x)).ToList();
            writeOk = new List<string>();
            readOk = needDefaultRead.Where(profile.ODataObjects.Contains).ToList();
            if (need.Count == 0 && needWrite.Count == 0 && needRead.Count == 0) return new List<string>();
            var r = client.Run(conn,
                new ComOp { Op = "rightsMap", Objects = need.Concat(needRead).Concat(needWrite).Concat(Access.DependencyObjects(needWrite)).Distinct().ToList(), Scope = profile.CatalogObjects.ToList() },
                new ComOp { Op = "listRoles" });
            var all = new HashSet<string>(((JArray)r[1]["roles"]).Select(x => (string)x["name"]));
            var plan = Access.PlanRoles(profile, have.Where(all.Contains), need.Concat(needRead), needWrite, r[0]);
            foreach (var s in plan.NoRole.Where(needWrite.Contains)) Log.Warn(Txt.F("WriteNoRole", s));
            writeOk = needWrite.Where(x => !plan.NoRole.Contains(x)).ToList();
            readOk.AddRange(needRead.Where(x => !plan.NoRole.Contains(x)));
            foreach (var s in plan.NoRole.Where(x => !needWrite.Contains(x) && !needRead.Contains(x))) Log.Info(Txt.F("ServiceNoRole", s));
            foreach (var kv in plan.Why) Log.Info(Txt.F("AccessRoleFor", kv.Value, kv.Key));
            foreach (var d in plan.DepMissing) Log.Warn(Txt.F("WriteDepNoRole", d));
            return plan.Extra.Distinct().ToList();
        }

        /// <summary>Роли, которые должны быть у bilem: роли профиля + добавленные «Доступом».</summary>
        public static List<string> ExpectedRoles(BaseConfig b) =>
            Profiles.For(b.Configuration).Roles.Concat(b.ExtraRoles ?? new List<string>()).Distinct().ToList();

        // ---------------- Удаление ----------------

        /// <summary>Убрать базу: публикация, пул, права пула на папку, пароль; пользователя bilem — по флагу (нужен логин администратора 1С).</summary>
        public bool Remove(string slug, bool dropUser, string adminUser = null, string adminPassword = null)
        {
            try
            {
                Begin("remove");
                var cfg = AgentConfig.Load();
                var b = cfg.Find(slug);
                if (b == null) { End(StepStatus.Fail); return Fail(Txt.F("NoSuchBase", slug), Txt.S("HintList")); }
                if (dropUser)
                {
                    var plat = Platform.Choose(Platform.Find(), b.PlatformVersion) ?? Platform.Choose(Platform.Find());
                    new ComClient(plat).Run(ComClient.FileConnection(b.Path, adminUser, adminPassword), new ComOp { Op = "dropUser", User = BilemUser, FullName = BilemFullName });
                    Log.Ok(Txt.F("UserDropped", BilemUser));
                }
                Publisher(Web.WebServerKind.Of(b)).Unpublish(b);
                if (File.Exists(b.SecretFile)) File.Delete(b.SecretFile);
                if (File.Exists(Paths.StateFile(slug))) File.Delete(Paths.StateFile(slug));
                cfg.Bases.Remove(b);
                // Последняя база этой разрядности — вернуть системную регистрацию COM, которая была до агента
                if (!cfg.Bases.Any(x => x.PlatformBits == b.PlatformBits))
                {
                    var restored = Platform.RestoreCom(cfg, b.PlatformBits);
                    if (restored != null) Log.Ok(restored);
                }
                cfg.Save();
                Log.Ok(Txt.F("Removed", slug, b.Publication, b.Pool));
                if (!dropUser) Log.Info(Txt.S("RemoveUserKept"));
                Log.Info(Txt.S("RemoveODataKept"));
                End(StepStatus.Ok);
                return true;
            }
            catch (AgentException e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail); return Fail(e.Message, e.Hint); }
            catch (Exception e) { if (_cur?.Status == StepStatus.Running) End(StepStatus.Fail); return Fail(Txt.F("Unexpected", e.GetType().Name, e.Message), Txt.S("HintSendLog")); }
        }

        // ---------------- Вспомогательное ----------------

        internal static Web.IWebServerPublisher Publisher(string kind) =>
            kind == Web.WebServerKind.Apache ? (Web.IWebServerPublisher)new Web.ApachePublisher() : new Web.IisPublisher();

        internal static string WebName(string kind) => Txt.S(kind == Web.WebServerKind.Apache ? "WebNameApache" : "WebNameIis");

        private void ReportPrevious(string slug)
        {
            try
            {
                var f = Paths.StateFile(slug);
                if (!File.Exists(f)) return;
                var s = JObject.Parse(File.ReadAllText(f));
                var failed = ((JArray)s["steps"]).FirstOrDefault(x => (string)x["Status"] == "Fail");
                if (failed != null) Log.Info(Txt.F("PreviousFailedAt", Txt.S("Step_" + (string)failed["Id"]), (DateTime)s["time"]));
            }
            catch { }
        }

        private static bool PlanDone()
        {
            Log.Info(Txt.S("PlanReady"));
            return true;
        }

        private bool Fail(string message, string hint)
        {
            hint = string.IsNullOrEmpty(hint) || hint == Txt.S("HintSendLog") ? Txt.S("HintCopySupport") : hint;
            FailMessage = message;
            FailHint = hint;
            Log.Fail(message);
            Log.Fail(Txt.S("WhatToDo") + " " + hint);
            // Причина — в той же строке, что и упавший шаг
            if (_cur?.Status == StepStatus.Fail && string.IsNullOrEmpty(_cur.Detail)) { _cur.Detail = RunLog.Short(RunLog.Mask(message), 160); StepChanged?.Invoke(_cur); }
            return false;
        }
    }
}
