import type { TFunction } from 'i18next';
import { ApiError } from './client';

/** The translation function of i18next (version 27 types it so precisely that no plain function type is accepted for it). */
export type Translate = TFunction;

/**
 * A text for the user for a failed API call (no technical wording, see docs/design/DESIGN.md). Codes are listed in
 * docs/api-errors.md; the ones about the mail connection are explained here for every screen that talks to the mail.
 */
// eslint-disable-next-line complexity -- 64 when the limit of 25 was introduced (VIN-316).
export function describeApiError(error: unknown, t: Translate): string {
  if (error instanceof ApiError) {
    switch (error.code) {
      case 'mail_unavailable':
      case 'mail_busy':
      case 'session_revoked':
      case 'identity_provider_unavailable':
      case 'uid_validity_changed':
      case 'not_found':
      case 'payload_too_large':
      case 'no_target_folder':
      case 'attachment_too_large':
      case 'attachments_too_large':
      case 'too_many_attachments':
      case 'identity_not_allowed':
      case 'two_factor_disabled':
      case 'two_factor_unavailable':
      case 'shared_state_reset':
      case 'two_factor_conflict':
      case 'second_factor_required':
      case 'filters_disabled':
      case 'filters_unavailable':
      case 'filters_foreign_script':
      case 'filters_invalid':
      case 'forwarding_disabled':
      case 'forwarding_not_confirmed':
      case 'folder_exists':
      case 'folder_protected':
      case 'folder_has_subfolders':
      case 'contacts_unavailable':
      case 'contact_changed':
      case 'contacts_disabled':
      case 'calendar_unavailable':
      case 'calendar_event_changed':
      case 'calendar_not_organizer':
      case 'calendar_disabled':
      case 'sender_rejected':
      case 'send_refused':
      case 'send_too_large':
      case 'send_uncertain':
      case 'unsubscribe_failed':
      case 'archive_too_large':
      case 'schedule_too_soon':
      case 'schedule_too_late':
      case 'too_many_scheduled':
      case 'scheduled_being_sent':
      case 'account_not_connected':
      case 'account_rejected':
      case 'not_for_this_mailbox':
      case 'transfer_disabled':
      case 'import_too_large':
      case 'import_invalid':
      case 'export_too_large':
      case 'transfer_busy':
      case 'transfer_capacity':
      case 'app_tokens_disabled':
      case 'webhooks_disabled':
      case 'webhook_address_refused':
        return t(`errors.${error.code}`);
      case 'recipient_rejected':
        return error.address
          ? t('errors.recipient_rejected_named', { address: error.address })
          : t('errors.recipient_rejected');
      case 'send_limit_reached': {
        // The wait can be a day: minutes for a short one, hours for a long one.
        const minutes = Math.max(1, Math.ceil((error.retryAfterSeconds ?? 3600) / 60));
        return minutes < 120
          ? t('errors.send_limit_reached_minutes', { minutes })
          : t('errors.send_limit_reached_hours', { hours: Math.ceil(minutes / 60) });
      }
      case 'too_many_requests': {
        const minutes = Math.max(1, Math.ceil((error.retryAfterSeconds ?? 60) / 60));
        return t('errors.too_many_requests', { minutes });
      }
    }
  }
  // fetch rejects with a TypeError when the browser cannot reach the application at all.
  if (error instanceof TypeError) return t('errors.network');
  return t('errors.unknown');
}
