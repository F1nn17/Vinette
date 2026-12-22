// Writes the mail corpus of this folder (VIN-315). Run it from backend/: `dotnet run tests/corpus/generate.cs tests/corpus`.
// The messages are invented: the addresses are under the reserved domains example.org / example.com / example.net, the people do not exist. The shape of
// each message (headers, the order of the parts, encodings) imitates what the named program is known to produce; none of them was taken from a real one.
// The keys are made for one run and thrown away: only signatures, encrypted bytes and the public certificate of the test authority are written.
// A run makes new keys, so the signed and encrypted files differ from run to run; the expectations in manifest.json stay true.
#:package MimeKit.Cryptography
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var output = args.Length > 0 ? args[0] : "tests/corpus";

const string Date = "Mon, 14 Dec 2026 10:15:00 +0100";
const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

void Save(string name, byte[] bytes) => File.WriteAllBytes(Path.Combine(output, name), bytes);

// A message written by hand: CRLF line ends, one byte per character of the given charset.
void Raw(string name, string text, string charset = "utf-8") =>
    Save(name, Encoding.GetEncoding(charset).GetBytes(text.ReplaceLineEndings("\n").Replace("\n", "\r\n")));

static string B64(string text, string charset = "utf-8") => Convert.ToBase64String(Encoding.GetEncoding(charset).GetBytes(text), Base64FormattingOptions.InsertLineBreaks);

static string Word(string text, string charset = "utf-8") => $"=?{charset}?B?{Convert.ToBase64String(Encoding.GetEncoding(charset).GetBytes(text))}?=";

static string Qp(string text, string charset)
{
    var builder = new StringBuilder();
    var length = 0;
    foreach (var b in Encoding.GetEncoding(charset).GetBytes(text.ReplaceLineEndings("\n")))
    {
        var piece = b == (byte)'\n' ? "\n" : b is >= 32 and <= 126 && b != (byte)'=' ? ((char)b).ToString() : $"={b:X2}";
        if (piece == "\n")
        {
            builder.Append('\n');
            length = 0;
            continue;
        }

        if (length + piece.Length > 72)
        {
            builder.Append("=\n");
            length = 0;
        }

        builder.Append(piece);
        length += piece.Length;
    }

    return builder.ToString();
}

// ----- Outlook -----
Raw("outlook-html-cid.eml", $"""
From: {Word("Мария Петрова", "windows-1251")} <maria@example.org>
To: bob@example.com
Subject: {Word("Отчёт за декабрь", "windows-1251")}
Date: {Date}
Message-ID: <outlook-1@example.org>
X-Mailer: Microsoft Outlook 16.0
MIME-Version: 1.0
Content-Type: multipart/related; boundary="----=_NextPart_000_0001"

------=_NextPart_000_0001
Content-Type: multipart/alternative; boundary="----=_NextPart_001_0002"

------=_NextPart_001_0002
Content-Type: text/plain; charset="windows-1251"
Content-Transfer-Encoding: quoted-printable

{Qp("Добрый день!\nОтчёт во вложении.", "windows-1251")}
------=_NextPart_001_0002
Content-Type: text/html; charset="windows-1251"
Content-Transfer-Encoding: quoted-printable

{Qp("<html><head><style>p.MsoNormal{margin:0}</style></head><body lang=RU><!--[if gte mso 9]><xml><o:p></o:p></xml><![endif]--><div class=WordSection1><p class=MsoNormal>Добрый день!<o:p></o:p></p><p class=MsoNormal><img width=1 height=1 src=\"cid:image001.png@01DB1234\"></p></div></body></html>", "windows-1251")}
------=_NextPart_001_0002--

------=_NextPart_000_0001
Content-Type: image/png; name="image001.png"
Content-Transfer-Encoding: base64
Content-ID: <image001.png@01DB1234>

{Png}
------=_NextPart_000_0001--

""");

Raw("outlook-winmail-attachment.eml", $"""
From: ivan@example.org
To: bob@example.com
Subject: {Word("Смета", "koi8-r")}
Date: {Date}
X-Mailer: Microsoft Outlook 16.0
MIME-Version: 1.0
Content-Type: multipart/mixed; boundary="mix"

--mix
Content-Type: text/plain; charset="koi8-r"
Content-Transfer-Encoding: 8bit

Смета во вложении.
--mix
Content-Type: application/ms-tnef; name="winmail.dat"
Content-Disposition: attachment; filename="winmail.dat"
Content-Transfer-Encoding: base64

eJ8+IgABAAAAAAAAAA==
--mix
Content-Type: application/octet-stream; name="{Word("смета декабрь.xlsx", "koi8-r")}"
Content-Disposition: attachment; filename="{Word("смета декабрь.xlsx", "koi8-r")}"
Content-Transfer-Encoding: base64

UEsDBBQAAAAIAA==
--mix--

""", "koi8-r");

// ----- Thunderbird -----
Raw("thunderbird-flowed-rfc2231.eml", $"""
From: =?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes("Олег Смирнов"))}?= <oleg@example.net>
To: bob@example.com
Subject: {Word("Re: Планы на неделю")}
Date: {Date}
User-Agent: Mozilla Thunderbird
In-Reply-To: <plan-0@example.com>
References: <plan-0@example.com>
MIME-Version: 1.0
Content-Type: multipart/mixed; boundary="------------tb0001"
Content-Language: ru

--------------tb0001
Content-Type: text/plain; charset=UTF-8; format=flowed
Content-Transfer-Encoding: 8bit

Привет! Встречаемся в среду,
а отчёт пришлю вечером.

> Когда встречаемся?
--------------tb0001
Content-Type: application/pdf;
 name*0*=UTF-8''%D0%9F%D0%BB%D0%B0%D0%BD%20;
 name*1*=%D1%80%D0%B0%D0%B1%D0%BE%D1%82.pdf
Content-Disposition: attachment;
 filename*0*=UTF-8''%D0%9F%D0%BB%D0%B0%D0%BD%20;
 filename*1*=%D1%80%D0%B0%D0%B1%D0%BE%D1%82.pdf
Content-Transfer-Encoding: base64

JVBERi0xLjQKJSVFT0YK
--------------tb0001--

""");

// ----- Apple Mail -----
Raw("apple-mail-inline-attachment.eml", $"""
From: Anna Berg <anna@example.org>
Content-Type: multipart/alternative;
	boundary="Apple-Mail=_AAAA"
Mime-Version: 1.0 (Mac OS X Mail 16.0)
Subject: {Word("Фото с дачи")}
Date: {Date}
To: bob@example.com
X-Mailer: Apple Mail (2.3731)

--Apple-Mail=_AAAA
Content-Transfer-Encoding: quoted-printable
Content-Type: text/plain;
	charset=utf-8

{Qp("Смотри фото.", "utf-8")}

--Apple-Mail=_AAAA
Content-Type: multipart/mixed;
	boundary="Apple-Mail=_BBBB"

--Apple-Mail=_BBBB
Content-Transfer-Encoding: quoted-printable
Content-Type: text/html;
	charset=utf-8

{Qp("<html><head><meta http-equiv=\"content-type\" content=\"text/html; charset=utf-8\"></head><body style=\"overflow-wrap: break-word;\"><div>Смотри фото.</div><img src=\"https://tracker.example.net/open.gif\"></body></html>", "utf-8")}

--Apple-Mail=_BBBB
Content-Disposition: inline;
	filename=IMG_0001.png
Content-Type: image/png;
	x-unix-mode=0644;
	name="IMG_0001.png"
Content-Transfer-Encoding: base64

{Png}

--Apple-Mail=_BBBB--

--Apple-Mail=_AAAA--

""");

// ----- Gmail -----
Raw("gmail-quoted-reply.eml", $"""
MIME-Version: 1.0
Date: {Date}
Message-ID: <CAF=abc123@mail.example.com>
Subject: {Word("Re: Договор")}
From: {Word("Пётр Кузнецов")} <petr@example.com>
To: bob@example.com
Content-Type: multipart/alternative; boundary="000000000000a1b2c3"

--000000000000a1b2c3
Content-Type: text/plain; charset="UTF-8"
Content-Transfer-Encoding: base64

{B64("Подписал, спасибо.\n\nпн, 14 дек. 2026 г. в 09:00, Bob <bob@example.com>:\n> Посмотри договор.")}
--000000000000a1b2c3
Content-Type: text/html; charset="UTF-8"
Content-Transfer-Encoding: base64

{B64("<div dir=\"ltr\">Подписал, спасибо.</div><br><div class=\"gmail_quote\"><div dir=\"ltr\" class=\"gmail_attr\">пн, 14 дек. 2026 г.:<br></div><blockquote class=\"gmail_quote\" style=\"margin:0 0 0 .8ex;border-left:1px solid #ccc;padding-left:1ex\">Посмотри договор.</blockquote></div>")}
--000000000000a1b2c3--

""");

// ----- charsets that are not the usual ones -----
foreach (var (name, charset, subject, body) in new[]
{
    ("charset-gb18030.eml", "gb18030", "会议通知", "明天上午十点开会。"),
    ("charset-iso-2022-jp.eml", "iso-2022-jp", "打ち合わせ", "明日の十時に会いましょう。"),
    ("charset-shift-jis.eml", "shift_jis", "請求書", "請求書を送ります。"),
    ("charset-euc-kr.eml", "euc-kr", "회의 안내", "내일 열 시에 만납시다."),
    ("charset-big5.eml", "big5", "會議通知", "明天上午十點開會。"),
    ("charset-cp866.eml", "cp866", "Старый клиент", "Письмо в кодировке DOS."),
})
{
    Raw(name, $"""
From: sender@example.org
To: bob@example.com
Subject: {Word(subject, charset)}
Date: {Date}
MIME-Version: 1.0
Content-Type: text/plain; charset={charset}
Content-Transfer-Encoding: base64

{B64(body, charset)}

""");
}

Raw("charset-mislabelled.eml", $"""
From: old@example.org
To: bob@example.com
Subject: {Word("Без кодировки")}
Date: {Date}
Content-Type: text/plain; charset=us-ascii
Content-Transfer-Encoding: 8bit

Привет из старой программы.

""");

// ----- invitations (iMIP) -----
static string Fold(string ics) => ics.ReplaceLineEndings("\r\n");

void Invitation(string name, string agent, string from, string to, string subject, string method, string ics)
{
    Raw(name, $"""
From: {from}
To: {to}
Subject: {Word(subject)}
Date: {Date}
X-Mailer: {agent}
MIME-Version: 1.0
Content-Type: multipart/alternative; boundary="inv"

--inv
Content-Type: text/plain; charset=utf-8
Content-Transfer-Encoding: 8bit

{subject}
--inv
Content-Type: text/calendar; charset=utf-8; method={method}
Content-Transfer-Encoding: base64

{B64(Fold(ics))}
--inv--

""");
}

Invitation("invite-outlook-request.eml", "Microsoft Outlook 16.0", "maria@example.org", "bob@example.com", "Планёрка", "REQUEST", """
BEGIN:VCALENDAR
PRODID:-//Microsoft Corporation//Outlook 16.0 MIMEDIR//EN
VERSION:2.0
METHOD:REQUEST
BEGIN:VTIMEZONE
TZID:W. Europe Standard Time
BEGIN:STANDARD
DTSTART:16011028T030000
RRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=10
TZOFFSETFROM:+0200
TZOFFSETTO:+0100
END:STANDARD
BEGIN:DAYLIGHT
DTSTART:16010325T020000
RRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=3
TZOFFSETFROM:+0100
TZOFFSETTO:+0200
END:DAYLIGHT
END:VTIMEZONE
BEGIN:VEVENT
UID:040000008200E00074C5B7101A82E0080000000000000001
SEQUENCE:0
SUMMARY;LANGUAGE=ru-RU:Планёрка
DTSTART;TZID="W. Europe Standard Time":20261216T100000
DTEND;TZID="W. Europe Standard Time":20261216T110000
ORGANIZER;CN="Мария Петрова":mailto:maria@example.org
ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE;CN=bob@example.com:mailto:bob@example.com
BEGIN:VALARM
ACTION:DISPLAY
TRIGGER:-PT15M
END:VALARM
END:VEVENT
END:VCALENDAR
""");

Invitation("invite-gmail-reply.eml", "Gmail", "petr@example.com", "maria@example.org", "Принято: Планёрка", "REPLY", """
BEGIN:VCALENDAR
PRODID:-//Google Inc//Google Calendar 70.9054//EN
VERSION:2.0
METHOD:REPLY
BEGIN:VEVENT
UID:040000008200E00074C5B7101A82E0080000000000000001
SEQUENCE:0
SUMMARY:Планёрка
DTSTART:20261216T090000Z
DTEND:20261216T100000Z
ORGANIZER;CN=maria@example.org:mailto:maria@example.org
ATTENDEE;CUTYPE=INDIVIDUAL;PARTSTAT=ACCEPTED;CN=petr@example.com:mailto:petr@example.com
END:VEVENT
END:VCALENDAR
""");

Invitation("invite-apple-cancel.eml", "Apple Mail (2.3731)", "anna@example.org", "bob@example.com", "Отменено: Обед", "CANCEL", """
BEGIN:VCALENDAR
PRODID:-//Apple Inc.//macOS 15.0//EN
VERSION:2.0
METHOD:CANCEL
BEGIN:VEVENT
UID:6F1C2B9E-0000-4000-8000-000000000001
SEQUENCE:2
STATUS:CANCELLED
SUMMARY:Обед
DTSTART;TZID=Europe/Berlin:20261217T130000
DURATION:PT1H
ORGANIZER;CN=Anna Berg:mailto:anna@example.org
ATTENDEE;PARTSTAT=NEEDS-ACTION:mailto:bob@example.com
END:VEVENT
END:VCALENDAR
""");

// ----- S/MIME -----
using var authorityKey = RSA.Create(2048);
var authorityRequest = new CertificateRequest("CN=Vinette corpus test CA", authorityKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
authorityRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign, true));
var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
using var authority = authorityRequest.CreateSelfSigned(from, from.AddYears(100));
Save("smime-ca.cer", authority.Export(X509ContentType.Cert));

X509Certificate2 Issue(string name, string address)
{
    using var key = RSA.Create(2048);
    var request = new CertificateRequest($"CN={name}, E={address}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder();
    names.AddEmailAddress(address);
    request.CertificateExtensions.Add(names.Build());
    request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment, true));
    using var issued = request.Create(authority, from, from.AddYears(99), RandomNumberGenerator.GetBytes(8));
    using var withKey = issued.CopyWithPrivateKey(key);
    return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
}

MimeMessage Envelope(string agent, string sender, string subject)
{
    var message = new MimeMessage { Subject = subject, Date = new DateTimeOffset(2026, 12, 14, 10, 15, 0, TimeSpan.FromHours(1)), MessageId = $"{Guid.NewGuid():N}@example.org" };
    message.From.Add(MailboxAddress.Parse(sender));
    message.To.Add(MailboxAddress.Parse("bob@example.com"));
    message.Headers.Add("X-Mailer", agent);
    return message;
}

void Write(string name, MimeMessage message)
{
    var options = FormatOptions.Default.Clone();
    options.NewLineFormat = NewLineFormat.Dos;
    using var stream = new MemoryStream();
    message.WriteTo(options, stream);
    Save(name, stream.ToArray());
}

var signer = Issue("Maria Petrova", "maria@example.org");
using (var context = new TemporarySecureMimeContext())
{
    var detached = Envelope("Microsoft Outlook 16.0", "maria@example.org", "Подписанное письмо");
    detached.Body = MultipartSigned.Create(context, new CmsSigner(signer), new TextPart("plain") { Text = "Согласовано. Подпись приложена." });
    Write("smime-outlook-signed.eml", detached);

    var opaque = Envelope("Apple Mail (2.3731)", "maria@example.org", "Подпись внутри конверта");
    opaque.Body = ApplicationPkcs7Mime.Sign(context, new CmsSigner(signer), new TextPart("plain") { Text = "Текст внутри подписи." });
    Write("smime-apple-opaque-signed.eml", opaque);

    var encrypted = Envelope("Mozilla Thunderbird", "maria@example.org", "Зашифрованное письмо");
    var recipient = new CmsRecipient(Issue("Bob", "bob@example.com").Export(X509ContentType.Cert) is var der ? new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(der) : null!);
    encrypted.Body = ApplicationPkcs7Mime.Encrypt(context, new CmsRecipientCollection { recipient }, new TextPart("plain") { Text = "Секрет." });
    Write("smime-thunderbird-encrypted.eml", encrypted);
}

// ----- PGP/MIME (RFC 3156), made with BouncyCastle -----
var random = new SecureRandom();
var generator = new RsaKeyPairGenerator();
generator.Init(new RsaKeyGenerationParameters(Org.BouncyCastle.Math.BigInteger.ValueOf(65537), random, 2048, 25));
var pair = new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral, generator.GenerateKeyPair(), DateTime.UtcNow);

static string Armor(Action<Stream> write)
{
    using var memory = new MemoryStream();
    using (var armored = new ArmoredOutputStream(memory))
    {
        write(armored);
    }

    return Encoding.ASCII.GetString(memory.ToArray()).ReplaceLineEndings("\n").TrimEnd();
}

const string SignedPart = "Content-Type: text/plain; charset=utf-8\nContent-Transfer-Encoding: base64\n\n0J/QvtC00L/QuNGB0LDQvdC+IFBHUC4=\n";
var signedBytes = Encoding.ASCII.GetBytes(SignedPart.TrimEnd('\n').Replace("\n", "\r\n"));
var signature = Armor(stream =>
{
    var signing = new PgpSignatureGenerator(PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
    signing.InitSign(PgpSignature.BinaryDocument, pair.PrivateKey);
    signing.Update(signedBytes);
    signing.Generate().Encode(new BcpgOutputStream(stream));
});

var cipher = Armor(stream =>
{
    var data = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, true, random);
    data.AddMethod(pair.PublicKey);
    var literal = new MemoryStream();
    var literalGenerator = new PgpLiteralDataGenerator();
    using (var part = literalGenerator.Open(literal, PgpLiteralData.Binary, "", signedBytes.Length, DateTime.UtcNow))
    {
        part.Write(signedBytes);
    }

    using var encryptedStream = data.Open(stream, literal.Length);
    encryptedStream.Write(literal.ToArray());
});

Raw("pgp-thunderbird-signed.eml", $"""
From: oleg@example.net
To: bob@example.com
Subject: {Word("Подписано OpenPGP")}
Date: {Date}
User-Agent: Mozilla Thunderbird
MIME-Version: 1.0
Content-Type: multipart/signed; micalg=pgp-sha256;
 protocol="application/pgp-signature"; boundary="------------pgps"

--------------pgps
{SignedPart.TrimEnd('\n')}
--------------pgps
Content-Type: application/pgp-signature; name="OpenPGP_signature.asc"
Content-Disposition: attachment; filename="OpenPGP_signature.asc"

{signature}

--------------pgps--

""");

Raw("pgp-apple-encrypted.eml", $"""
From: anna@example.org
To: bob@example.com
Subject: ...
Date: {Date}
X-Mailer: Apple Mail (2.3731)
MIME-Version: 1.0
Content-Type: multipart/encrypted; protocol="application/pgp-encrypted";
 boundary="pgpe"

--pgpe
Content-Type: application/pgp-encrypted

Version: 1

--pgpe
Content-Type: application/octet-stream; name="encrypted.asc"
Content-Disposition: inline; filename="encrypted.asc"

{cipher}

--pgpe--

""");

Console.WriteLine($"Written to {Path.GetFullPath(output)}");
