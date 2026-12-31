using System.Net;
using System.Text.RegularExpressions;

namespace Hotspot;

/// <summary>
/// The guest pages are written in Turkish; this swaps whole text nodes for the guest's language. What a guest typed only
/// ever stands in attributes, so it is never touched. A text without a translation stays Turkish (the end-to-end test looks for those).
/// </summary>
public static partial class Languages
{
    public static readonly (string Code, string Name)[] All = [("tr", "Türkçe"), ("en", "English"), ("de", "Deutsch"), ("ru", "Русский"), ("ar", "العربية")];
    private const string Cookie = "dil";

    /// <summary>Chosen by hand first, then the phone's language; English for languages that are not here.</summary>
    public static string Of(HttpContext http)
    {
        if (http.Items[Cookie] is string now) return now;
        if (http.Request.Cookies[Cookie] is { } saved && Known(saved)) return saved;
        var wanted = http.Request.GetTypedHeaders().AcceptLanguage.OrderByDescending(l => l.Quality ?? 1).Select(l => l.Value.ToString().Split('-')[0].ToLowerInvariant()).Where(l => l != "*").ToList();
        return wanted.Count == 0 ? "tr" : wanted.FirstOrDefault(Known) ?? "en";
    }

    public static void Choose(HttpContext http, string? code)
    {
        if (code is null || !Known(code)) return;
        http.Items[Cookie] = code;
        http.Response.Cookies.Append(Cookie, code, new() { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromDays(180) });
    }

    /// <summary>For the preview in the panel: this request only, nothing is remembered.</summary>
    public static void Show(HttpContext http, string? code) => http.Items[Cookie] = code is not null && Known(code) ? code : "tr";

    public static string Translate(string html, string code)
    {
        var column = Array.FindIndex(All, l => l.Code == code) - 1;
        return column < 0 ? html : Text().Replace(html, m =>
        {
            var raw = m.Groups[1].Value; var text = raw.Trim();
            if (text == "" || !Words.TryGetValue(WebUtility.HtmlDecode(text), out var words)) return m.Value;
            return ">" + raw.Replace(text, Portal.E(words[column])) + "<";
        });
    }

    private static bool Known(string code) => All.Any(l => l.Code == code);
    [GeneratedRegex(">([^<>]+)<")] private static partial Regex Text();

    // English, German, Russian, Arabic
    private static readonly Dictionary<string, string[]> Words = new()
    {
        ["WiFi girişi"] = ["WiFi login", "WLAN-Anmeldung", "Вход в WiFi", "تسجيل الدخول إلى WiFi"],
        ["Bu sayfa, misafir WiFi ağına bağlandığınızda kendiliğinden açılır."] = ["This page opens by itself when you join the guest WiFi.", "Diese Seite öffnet sich von selbst, wenn Sie sich mit dem Gäste-WLAN verbinden.", "Эта страница открывается сама при подключении к гостевой сети WiFi.", "تفتح هذه الصفحة تلقائيًا عند الاتصال بشبكة WiFi للضيوف."],
        ["Misafir WiFi ağına bağlıysanız giriş için düğmeye basın."] = ["If you are on the guest WiFi, press the button to log in.", "Wenn Sie mit dem Gäste-WLAN verbunden sind, drücken Sie zum Anmelden die Taste.", "Если вы подключены к гостевому WiFi, нажмите кнопку для входа.", "إذا كنت متصلاً بشبكة WiFi للضيوف، فاضغط على الزر لتسجيل الدخول."],
        ["Sayfa açılmıyorsa zaten bağlı olabilirsiniz veya misafir WiFi ağında değilsiniz."] = ["If the page does not open, you may already be connected or you are not on the guest WiFi.", "Wenn sich die Seite nicht öffnet, sind Sie möglicherweise bereits verbunden oder nicht im Gäste-WLAN.", "Если страница не открывается, возможно, вы уже подключены или не находитесь в гостевом WiFi.", "إذا لم تُفتح الصفحة، فقد تكون متصلاً بالفعل أو لست على شبكة WiFi للضيوف."],
        ["Geçersiz istek"] = ["Invalid request", "Ungültige Anfrage", "Неверный запрос", "طلب غير صالح"],
        ["WiFi'ı kapatıp yeniden açın."] = ["Turn WiFi off and on again.", "Schalten Sie WLAN aus und wieder ein.", "Выключите и снова включите WiFi.", "أوقف WiFi ثم شغّله مرة أخرى."],
        ["Bağlantı kurulamadı"] = ["Could not connect", "Verbindung fehlgeschlagen", "Не удалось подключиться", "تعذّر الاتصال"],
        ["Girişin süresi dolmuş olabilir. WiFi'ı kapatıp yeniden açın ve tekrar deneyin."] = ["The login may have expired. Turn WiFi off and on again, then retry.", "Die Anmeldung ist möglicherweise abgelaufen. Schalten Sie WLAN aus und wieder ein und versuchen Sie es erneut.", "Возможно, время входа истекло. Выключите и снова включите WiFi и повторите попытку.", "ربما انتهت مهلة تسجيل الدخول. أوقف WiFi ثم شغّله وحاول مرة أخرى."],
        ["Bağlantı kapatıldı"] = ["Disconnected", "Verbindung getrennt", "Соединение завершено", "تم قطع الاتصال"],
        ["Oturumun süresi doldu"] = ["This page has expired", "Diese Seite ist abgelaufen", "Время страницы истекло", "انتهت صلاحية هذه الصفحة"],
        ["WiFi'ı kapatıp yeniden açın; giriş sayfası tekrar gelecek."] = ["Turn WiFi off and on again; the login page will come back.", "Schalten Sie WLAN aus und wieder ein; die Anmeldeseite erscheint erneut.", "Выключите и снова включите WiFi — страница входа появится снова.", "أوقف WiFi ثم شغّله، وستظهر صفحة تسجيل الدخول من جديد."],
        ["Günlük internet hakkınız doldu"] = ["Your daily data is used up", "Ihr Tagesvolumen ist aufgebraucht", "Дневной лимит трафика исчерпан", "لقد استنفدت حصتك اليومية"],
        ["Yarın yeniden bağlanabilirsiniz."] = ["You can connect again tomorrow.", "Morgen können Sie sich wieder verbinden.", "Вы сможете подключиться снова завтра.", "يمكنك الاتصال مجددًا غدًا."],
        ["Doğrulandı"] = ["Verified", "Bestätigt", "Подтверждено", "تم التحقق"],
        ["İnternete bağlanıyorsunuz. Sayfa ilerlemezse düğmeye dokunun."] = ["Connecting you to the internet. If nothing happens, tap the button.", "Sie werden mit dem Internet verbunden. Falls nichts passiert, tippen Sie auf die Schaltfläche.", "Подключаем вас к интернету. Если ничего не происходит, нажмите кнопку.", "جارٍ توصيلك بالإنترنت. إذا لم يحدث شيء، فاضغط على الزر."],
        ["İnternete bağlanıyorsunuz. Sayfa ilerlemezse"] = ["Connecting you to the internet. If nothing happens,", "Sie werden mit dem Internet verbunden. Falls nichts passiert,", "Подключаем вас к интернету. Если ничего не происходит,", "جارٍ توصيلك بالإنترنت. إذا لم يحدث شيء،"],
        ["buraya dokunun"] = ["tap here", "tippen Sie hier", "нажмите здесь", "اضغط هنا"],
        ["İnternete bağlan"] = ["Go online", "Mit dem Internet verbinden", "Подключиться", "الاتصال بالإنترنت"],
        ["Kullanım koşullarını ve aydınlatma metnini"] = ["Terms of use and privacy notice", "Nutzungsbedingungen und Datenschutzhinweis", "Условия использования и уведомление о данных", "شروط الاستخدام وإشعار الخصوصية"],
        ["okudum, kabul ediyorum."] = [": I have read and accept them.", ": gelesen und akzeptiert.", ": прочитано, принимаю.", ": قرأتها وأوافق عليها."],
        ["Kullanıcı girişi"] = ["Account login", "Anmeldung mit Konto", "Вход по учётной записи", "الدخول بحساب"],
        ["İşletmenin size verdiği kullanıcı adı ve parolayı yazın."] = ["Enter the user name and password the venue gave you.", "Geben Sie den Benutzernamen und das Passwort ein, die Sie vom Haus erhalten haben.", "Введите имя пользователя и пароль, полученные от заведения.", "أدخل اسم المستخدم وكلمة المرور اللذين حصلت عليهما من المكان."],
        ["Kullanıcı adı"] = ["User name", "Benutzername", "Имя пользователя", "اسم المستخدم"],
        ["Parola"] = ["Password", "Passwort", "Пароль", "كلمة المرور"],
        ["Bağlan"] = ["Connect", "Verbinden", "Подключиться", "اتصال"],
        ["SMS kodu ile gir"] = ["Use an SMS code", "Mit SMS-Code anmelden", "Войти по коду из SMS", "الدخول برمز SMS"],
        ["Bilet kodu ile gir"] = ["Use a voucher", "Mit Gutscheincode anmelden", "Войти по ваучеру", "الدخول بقسيمة"],
        ["Kullanıcı adı ile gir"] = ["Use an account", "Mit Benutzernamen anmelden", "Войти по имени пользователя", "الدخول باسم المستخدم"],
        ["Bilet ile giriş"] = ["Voucher login", "Anmeldung mit Gutschein", "Вход по ваучеру", "الدخول بقسيمة"],
        ["İşletmenin verdiği 8 karakterlik kodu yazın."] = ["Enter the 8-character code from the venue.", "Geben Sie den 8-stelligen Code des Hauses ein.", "Введите код из 8 символов, полученный от заведения.", "أدخل الرمز المكوّن من 8 خانات الذي حصلت عليه من المكان."],
        ["Bilet kodu"] = ["Voucher code", "Gutscheincode", "Код ваучера", "رمز القسيمة"],
        ["İnternete bağlanın"] = ["Get online", "Ins Internet", "Подключение к интернету", "اتصل بالإنترنت"],
        ["Telefonunuza 6 haneli bir kod göndereceğiz."] = ["We will send a 6-digit code to your phone. Turkish mobile numbers only.", "Wir senden einen 6-stelligen Code an Ihr Telefon. Nur türkische Mobilnummern.", "Мы отправим 6-значный код на ваш телефон. Только турецкие мобильные номера.", "سنرسل رمزًا من 6 أرقام إلى هاتفك. أرقام الجوال التركية فقط."],
        ["Cep telefonu"] = ["Mobile number", "Mobilnummer", "Мобильный телефон", "رقم الجوال"],
        ["Kod gönder"] = ["Send code", "Code senden", "Отправить код", "إرسال الرمز"],
        ["Kodu yazın"] = ["Enter the code", "Code eingeben", "Введите код", "أدخل الرمز"],
        ["numarasına gelen kodu yazın. Kod 3 dakika geçerlidir."] = [": enter the code sent to this number. It is valid for 3 minutes.", ": Geben Sie den an diese Nummer gesendeten Code ein. Er ist 3 Minuten gültig.", ": введите код, отправленный на этот номер. Он действует 3 минуты.", ": أدخل الرمز المرسل إلى هذا الرقم. الرمز صالح لمدة 3 دقائق."],
        ["Doğrulama kodu"] = ["Verification code", "Bestätigungscode", "Код подтверждения", "رمز التحقق"],
        ["Yeni kod gönder"] = ["Send a new code", "Neuen Code senden", "Отправить новый код", "إرسال رمز جديد"],
        ["Ad soyad"] = ["Full name", "Vor- und Nachname", "Имя и фамилия", "الاسم الكامل"],
        ["Kimi ziyarete geldiniz?"] = ["Who are you visiting?", "Wen besuchen Sie?", "К кому вы пришли?", "من تزور؟"],
        ["Gizli kelime"] = ["Secret word", "Codewort", "Секретное слово", "الكلمة السرية"],
        ["Adınızı ve soyadınızı yazın."] = ["Enter your first and last name.", "Geben Sie Ihren Vor- und Nachnamen ein.", "Введите имя и фамилию.", "أدخل اسمك الأول واسم العائلة."],
        ["Kimi ziyarete geldiğinizi yazın."] = ["Enter who you are visiting.", "Geben Sie an, wen Sie besuchen.", "Укажите, к кому вы пришли.", "اكتب اسم الشخص الذي تزوره."],
        ["Gizli kelime yanlış. İşletmeye sorun."] = ["Wrong secret word. Please ask the venue.", "Falsches Codewort. Bitte fragen Sie das Haus.", "Неверное секретное слово. Спросите у администрации.", "الكلمة السرية غير صحيحة. اسأل إدارة المكان."],
        ["Onay bekleniyor"] = ["Waiting for approval", "Warten auf Freigabe", "Ожидание подтверждения", "في انتظار الموافقة"],
        ["Numaranız doğrulandı. İşletme bağlantınızı onaylayınca internet açılır. Bu sayfayı kapatmayın."] = ["Your number is verified. You will be online once the venue approves. Keep this page open.", "Ihre Nummer ist bestätigt. Sobald das Haus zustimmt, sind Sie online. Lassen Sie diese Seite geöffnet.", "Ваш номер подтверждён. Интернет откроется после одобрения администрацией. Не закрывайте страницу.", "تم التحقق من رقمك. سيُفتح الإنترنت بعد موافقة إدارة المكان. لا تغلق هذه الصفحة."],
        ["Şimdi kontrol et"] = ["Check now", "Jetzt prüfen", "Проверить сейчас", "تحقق الآن"],
        ["Bağlantı açılmadı"] = ["Not connected", "Nicht verbunden", "Подключение не выполнено", "لم يتم الاتصال"],
        ["İşletme bağlantı isteğinizi onaylamadı."] = ["The venue did not approve your request.", "Das Haus hat Ihre Anfrage nicht freigegeben.", "Администрация не одобрила ваш запрос.", "لم توافق إدارة المكان على طلبك."],
        ["İsteğiniz zamanında yanıtlanmadı. WiFi'ı kapatıp yeniden açın ve tekrar deneyin."] = ["Your request was not answered in time. Turn WiFi off and on and try again.", "Ihre Anfrage wurde nicht rechtzeitig beantwortet. Schalten Sie WLAN aus und wieder ein und versuchen Sie es erneut.", "На ваш запрос не ответили вовремя. Выключите и включите WiFi и попробуйте снова.", "لم يُرَد على طلبك في الوقت المناسب. أوقف WiFi ثم شغّله وحاول مرة أخرى."],
        ["Bu cihaz ile bağlantı kurulamıyor. Lütfen işletmeye başvurun."] = ["This device cannot be used. Please ask the venue.", "Dieses Gerät kann nicht verwendet werden. Bitte wenden Sie sich an das Haus.", "Это устройство нельзя использовать. Обратитесь к администрации.", "لا يمكن استخدام هذا الجهاز. يرجى مراجعة إدارة المكان."],
        // Messages
        ["Ağ geçidi girişi kabul etmedi. Yeniden deneyin."] = ["The network did not accept the login. Please try again.", "Das Netzwerk hat die Anmeldung nicht angenommen. Bitte erneut versuchen.", "Сеть не приняла вход. Попробуйте ещё раз.", "لم تقبل الشبكة تسجيل الدخول. حاول مرة أخرى."],
        ["Devam etmek için kullanım koşullarını kabul edin."] = ["Accept the terms of use to continue.", "Akzeptieren Sie die Nutzungsbedingungen, um fortzufahren.", "Чтобы продолжить, примите условия использования.", "وافق على شروط الاستخدام للمتابعة."],
        ["Geçerli bir cep telefonu numarası yazın. Örnek: 0532 123 45 67"] = ["Enter a valid Turkish mobile number. Example: 0532 123 45 67", "Geben Sie eine gültige türkische Mobilnummer ein. Beispiel: 0532 123 45 67", "Введите действительный турецкий мобильный номер. Пример: 0532 123 45 67", "أدخل رقم جوال تركيًا صالحًا. مثال: 0532 123 45 67"],
        ["Kod 6 haneli olmalı."] = ["The code has 6 digits.", "Der Code hat 6 Ziffern.", "Код состоит из 6 цифр.", "الرمز مكوّن من 6 أرقام."],
        ["Kod yanlış veya süresi dolmuş. Tekrar deneyin ya da yeni kod isteyin."] = ["Wrong or expired code. Try again or ask for a new one.", "Code falsch oder abgelaufen. Versuchen Sie es erneut oder fordern Sie einen neuen an.", "Код неверен или истёк. Попробуйте ещё раз или запросите новый.", "الرمز خاطئ أو منتهي الصلاحية. حاول مرة أخرى أو اطلب رمزًا جديدًا."],
        ["Kullanıcı adı veya parola yanlış. 5 hatalı denemeden sonra hesap 5 dakika kilitlenir."] = ["Wrong user name or password. After 5 wrong tries the account is locked for 5 minutes.", "Benutzername oder Passwort falsch. Nach 5 Fehlversuchen wird das Konto 5 Minuten gesperrt.", "Неверное имя пользователя или пароль. После 5 ошибок учётная запись блокируется на 5 минут.", "اسم المستخدم أو كلمة المرور غير صحيحة. بعد 5 محاولات خاطئة يُقفل الحساب لمدة 5 دقائق."],
        ["Bilet kodu geçersiz, süresi dolmuş veya giriş hakkı bitmiş."] = ["The voucher is invalid, expired or used up.", "Der Gutschein ist ungültig, abgelaufen oder aufgebraucht.", "Ваучер недействителен, истёк или уже использован.", "القسيمة غير صالحة أو منتهية أو مستنفدة."],
        ["Bu numara ile bağlantı kurulamıyor. Lütfen işletmeye başvurun."] = ["This number cannot be used. Please ask the venue.", "Diese Nummer kann nicht verwendet werden. Bitte wenden Sie sich an das Haus.", "Этот номер нельзя использовать. Обратитесь к администрации.", "لا يمكن استخدام هذا الرقم. يرجى مراجعة إدارة المكان."],
        ["Az önce bir kod gönderildi. Yeni kod için 1 dakika bekleyin."] = ["A code was just sent. Wait 1 minute for a new one.", "Ein Code wurde gerade gesendet. Warten Sie 1 Minute auf einen neuen.", "Код только что отправлен. Новый можно запросить через 1 минуту.", "أُرسل رمز للتو. انتظر دقيقة واحدة لطلب رمز جديد."],
        ["Çok fazla kod istendi. Lütfen bir saat sonra tekrar deneyin."] = ["Too many codes requested. Try again in an hour.", "Zu viele Codes angefordert. Versuchen Sie es in einer Stunde erneut.", "Запрошено слишком много кодов. Попробуйте через час.", "طُلبت رموز كثيرة. حاول مرة أخرى بعد ساعة."],
        ["Şu anda kod gönderilemiyor. Lütfen işletmeye başvurun."] = ["Codes cannot be sent right now. Please ask the venue.", "Derzeit können keine Codes gesendet werden. Bitte wenden Sie sich an das Haus.", "Сейчас отправить код нельзя. Обратитесь к администрации.", "لا يمكن إرسال الرموز الآن. يرجى مراجعة إدارة المكان."],
        ["SMS gönderilemedi. Lütfen biraz sonra tekrar deneyin."] = ["The SMS could not be sent. Please try again shortly.", "Die SMS konnte nicht gesendet werden. Bitte versuchen Sie es gleich noch einmal.", "Не удалось отправить SMS. Попробуйте чуть позже.", "تعذّر إرسال الرسالة. حاول مرة أخرى بعد قليل."],
    };
}
