namespace Vinette.Api.Errors;

/// <summary>
/// Catalog of machine-readable error codes returned in the "code" member of ProblemDetails.
/// The frontend maps codes to user-facing texts; keep docs/api-errors.md in sync.
/// </summary>
public static class ErrorCodes
{
    public const string BadRequest = "bad_request";

    /// <summary>Import and export are switched off (<c>Transfer:Enabled</c>) (404).</summary>
    public const string TransferDisabled = "transfer_disabled";

    /// <summary>The file sent for import is larger than <c>Transfer:MaxImportBytes</c> (413).</summary>
    public const string ImportTooLarge = "import_too_large";

    /// <summary>The file sent for import is not an mbox file, a mail or a zip of mails (400).</summary>
    public const string ImportInvalid = "import_invalid";

    /// <summary>The folder is larger than one export may take (<c>Transfer:MaxExportMessages</c>, <c>Transfer:MaxExportBytes</c>) (413).</summary>
    public const string ExportTooLarge = "export_too_large";

    /// <summary>An import or export of this mailbox is already running (429).</summary>
    public const string TransferBusy = "transfer_busy";

    /// <summary>This instance runs as many imports and exports as it may, or has no room for another upload (503, with Retry-After).</summary>
    public const string TransferCapacity = "transfer_capacity";

    /// <summary>Tokens for scripts are off (<c>AppTokens:Enabled</c>), or the sign-in is through the organization (404).</summary>
    public const string AppTokensDisabled = "app_tokens_disabled";

    /// <summary>The mailbox already has the most live tokens (<c>AppTokens:MaxPerMailbox</c>) (409).</summary>
    public const string TooManyTokens = "too_many_tokens";

    /// <summary>A request made with a token asked for something the token's rights do not cover (403).</summary>
    public const string TokenScope = "token_scope";

    /// <summary>The token is wrong, revoked or has run out (401).</summary>
    public const string TokenInvalid = "token_invalid";

    /// <summary>Too many requests with one token or too many wrong tokens from one address (429).</summary>
    public const string TokenRateLimited = "token_rate_limited";

    /// <summary>Webhooks are off (<c>Webhooks:Enabled</c>) (404).</summary>
    public const string WebhooksDisabled = "webhooks_disabled";

    /// <summary>The address given for a webhook is not an https address of a public host on an allowed port (400).</summary>
    public const string WebhookAddressRefused = "webhook_address_refused";


    /// <summary>The mailbox the request names is not one of the connected accounts of the session (409).</summary>
    public const string AccountNotConnected = "account_not_connected";

    /// <summary>Extra mailboxes are not enabled (<c>Accounts:Enabled</c>), or the sign-in is through the organization (404).</summary>
    public const string AccountsDisabled = "accounts_disabled";

    /// <summary>The user already has the most extra mailboxes (<c>Accounts:MaxPerUser</c>) (409).</summary>
    public const string TooManyAccounts = "too_many_accounts";

    /// <summary>The mail server of the extra account does not accept the login or the password (401).</summary>
    public const string AccountRejected = "account_rejected";

    /// <summary>The mailbox is on the main mail server and has the second sign-in step on in Vinette, so it cannot be connected as an extra mailbox (403).</summary>
    public const string AccountTwoFactor = "account_two_factor";

    /// <summary>The mailbox is not available for what was asked (contacts, calendar, filters, scheduled sending… are of the main mailbox only) (400).</summary>
    public const string NotForThisMailbox = "not_for_this_mailbox";
    public const string ValidationFailed = "validation_failed";
    public const string Unauthorized = "unauthorized";
    public const string InvalidCredentials = "invalid_credentials";
    public const string MailBusy = "mail_busy";
    public const string SessionRevoked = "session_revoked";
    public const string UidValidityChanged = "uid_validity_changed";
    public const string MailUnavailable = "mail_unavailable";
    public const string Forbidden = "forbidden";
    public const string CsrfFailed = "csrf_failed";
    public const string OriginNotAllowed = "origin_not_allowed";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string NoTargetFolder = "no_target_folder";
    public const string NotInTrash = "not_in_trash";
    public const string NotInSent = "not_in_sent";

    /// <summary>409: too many postponed messages and reminders are kept (<c>UserSettings.MaxSnoozes</c>).</summary>
    public const string TooManySnoozed = "too_many_snoozed";
    /// <summary>404: Web Push is not switched on (<c>Push:Enabled</c>).</summary>
    public const string PushDisabled = "push_disabled";
    /// <summary>400: the subscription of a browser is not valid (not https of a push service, wrong keys).</summary>
    public const string PushSubscriptionInvalid = "push_subscription_invalid";
    /// <summary>409: the mailbox has as many devices subscribed as <c>Push:MaxSubscriptionsPerMailbox</c> allows.</summary>
    public const string TooManyPushDevices = "too_many_push_devices";
    public const string PayloadTooLarge = "payload_too_large";
    public const string AttachmentTooLarge = "attachment_too_large";
    public const string AttachmentsTooLarge = "attachments_too_large";
    public const string TooManyAttachments = "too_many_attachments";
    /// <summary>The mail server does not let the mailbox send as the chosen "From" address (422).</summary>
    public const string SenderRejected = "sender_rejected";

    public const string RecipientRejected = "recipient_rejected";
    public const string SendRefused = "send_refused";
    public const string SendTooLarge = "send_too_large";
    public const string SendUncertain = "send_uncertain";

    /// <summary>The mailing list did not accept the request to leave it, or could not be reached (502).</summary>
    public const string UnsubscribeFailed = "unsubscribe_failed";

    /// <summary>The message has too many or too large attachments to be put in one archive (413).</summary>
    public const string ArchiveTooLarge = "archive_too_large";
    public const string ScheduleTooSoon = "schedule_too_soon";
    public const string ScheduleTooLate = "schedule_too_late";
    public const string TooManyScheduled = "too_many_scheduled";

    /// <summary>The scheduled message is being handed to the mail server this moment and cannot be taken back (409).</summary>
    public const string ScheduledBeingSent = "scheduled_being_sent";
    public const string TooManyRequests = "too_many_requests";
    public const string SendLimitReached = "send_limit_reached";
    public const string InternalError = "internal_error";
    public const string ServiceUnavailable = "service_unavailable";

    /// <summary>The shared state of several instances (Redis) cannot be reached; what it guards is refused (503).</summary>
    public const string SharedStateUnavailable = "shared_state_unavailable";

    /// <summary>The identity provider of the SSO mode cannot be reached and the access token has run out (503).</summary>
    public const string IdentityProviderUnavailable = "identity_provider_unavailable";

    /// <summary>The sign-in way asked for is not the one this installation uses (<c>Auth:Mode</c>): a password where only SSO is allowed, or the reverse (404).</summary>
    public const string LoginMethodDisabled = "login_method_disabled";

    /// <summary>Changing the password is not set up on this installation, or not possible in its sign-in mode (404).</summary>
    public const string PasswordChangeDisabled = "password_change_disabled";

    /// <summary>The old password given for a change of password is wrong (400).</summary>
    public const string WrongPassword = "wrong_password";

    /// <summary>The new password is too short, or the same as the old one (422).</summary>
    public const string PasswordTooWeak = "password_too_weak";

    /// <summary>The service that keeps the passwords refused the new one (422).</summary>
    public const string PasswordRefused = "password_refused";

    /// <summary>The service that keeps the passwords could not be reached; nothing was changed (503).</summary>
    public const string PasswordChangeUnavailable = "password_change_unavailable";

    /// <summary>The address «From» is not one the user may send from: not the mailbox and not one of the saved addresses, or its domain is not allowed (400).</summary>
    public const string IdentityNotAllowed = "identity_not_allowed";

    /// <summary>The address book is not set up on this installation, or not possible in its sign-in mode (404).</summary>
    public const string ContactsDisabled = "contacts_disabled";

    /// <summary>The address book server could not be reached or did not take the mailbox's login (503).</summary>
    public const string ContactsUnavailable = "contacts_unavailable";

    /// <summary>The calendar is not set up on this installation, or not possible in its sign-in mode (404).</summary>
    public const string CalendarDisabled = "calendar_disabled";

    /// <summary>The calendar server could not be reached or did not take the mailbox's login (503).</summary>
    public const string CalendarUnavailable = "calendar_unavailable";

    /// <summary>The event was changed since the version the change started from (409).</summary>
    public const string CalendarEventChanged = "calendar_event_changed";

    /// <summary>Only the organizer of an event can change who is invited and tell them (400).</summary>
    public const string CalendarNotOrganizer = "calendar_not_organizer";

    /// <summary>The message holds no invitation, or one that cannot be answered (a called-off meeting, an answer of someone else, no organizer to answer to) (400).</summary>
    public const string NoInvitation = "no_invitation";
    public const string NoPgp = "no_pgp";

    /// <summary>Looking up keys of recipients (Web Key Directory) is switched off (<c>Pgp:Wkd:Enabled</c>) (404).</summary>
    public const string WkdDisabled = "wkd_disabled";

    /// <summary>The recipient's domain publishes no key for the address (404).</summary>
    public const string WkdNotFound = "wkd_not_found";

    /// <summary>The mailbox asked for too many keys in a short time (429).</summary>
    public const string WkdRateLimited = "wkd_rate_limited";

    /// <summary>The filters (rules, automatic answer, forwarding) are not set up on this installation, or not possible in its sign-in mode (404).</summary>
    public const string FiltersDisabled = "filters_disabled";

    /// <summary>The ManageSieve service could not be reached or did not take the mailbox's login (503).</summary>
    public const string FiltersUnavailable = "filters_unavailable";

    /// <summary>The mailbox has a script that Vinette did not write; it is not replaced (409).</summary>
    public const string FiltersForeignScript = "filters_foreign_script";

    /// <summary>The rules, the answer or the forwarding are not valid, or the mail server did not accept the script (400).</summary>
    public const string FiltersInvalid = "filters_invalid";

    /// <summary>The administrator does not allow sending mail on to other addresses (400).</summary>
    public const string ForwardingDisabled = "forwarding_disabled";

    /// <summary>The forwarding was not confirmed by the user (400).</summary>
    public const string ForwardingNotConfirmed = "forwarding_not_confirmed";

    /// <summary>The contact was changed by someone else since the version a change started from (409).</summary>
    public const string ContactChanged = "contact_changed";

    /// <summary>The folder is one the mailbox needs (inbox, drafts, sent, archive, spam, trash): it cannot be renamed, moved or deleted (409).</summary>
    public const string FolderProtected = "folder_protected";

    /// <summary>A folder with this name exists already at that place (409).</summary>
    public const string FolderExists = "folder_exists";

    /// <summary>The folder has folders inside it: move or delete those first (409).</summary>
    public const string FolderHasSubfolders = "folder_has_subfolders";

    /// <summary>The second-factor code, passkey or recovery code is wrong (or the sign-in step has run out).</summary>
    public const string SecondFactorInvalid = "second_factor_invalid";

    /// <summary>The second factor is not offered here (not enabled, or the sign-in is through the organization).</summary>
    public const string TwoFactorDisabled = "two_factor_disabled";

    /// <summary>The second-factor data cannot be read or written now.</summary>
    public const string TwoFactorUnavailable = "two_factor_unavailable";

    /// <summary>The second factor to turn on is already on, or the passkey limit is reached.</summary>
    public const string TwoFactorConflict = "two_factor_conflict";

    /// <summary>The installation requires a second step of signing in (<c>Hardening:Enabled</c>) and this mailbox has none: set one up first (403).</summary>
    public const string SecondFactorSetupRequired = "second_factor_setup_required";

    /// <summary>The installation requires a second step of signing in, so the last one cannot be turned off (409).</summary>
    public const string SecondFactorRequired = "second_factor_required";

    /// <summary>The security state in the shared store was lost or replaced: signing in is closed until an administrator accepts that (503, VIN-313).</summary>
    public const string SharedStateReset = "shared_state_reset";

    /// <summary>Prefix of the ProblemDetails "type" URI.</summary>
    public const string TypePrefix = "urn:vinette:error:";

    /// <summary>Default code for an HTTP status when a handler did not set a specific one.</summary>
    public static string ForStatus(int status) => status switch
    {
        StatusCodes.Status400BadRequest => BadRequest,
        StatusCodes.Status401Unauthorized => Unauthorized,
        StatusCodes.Status403Forbidden => Forbidden,
        StatusCodes.Status404NotFound => NotFound,
        StatusCodes.Status409Conflict => Conflict,
        StatusCodes.Status413PayloadTooLarge => PayloadTooLarge,
        StatusCodes.Status429TooManyRequests => TooManyRequests,
        StatusCodes.Status503ServiceUnavailable => ServiceUnavailable,
        >= 500 => InternalError,
        _ => BadRequest,
    };
}
