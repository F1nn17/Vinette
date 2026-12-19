import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import i18n from '@/shared/i18n';
import { apiGet, apiPost, apiRequest } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';

export type PushState = components['schemas']['PushStateResponse'];
export type PushDevice = components['schemas']['PushDeviceDto'];

const THIS_DEVICE_KEY = 'vinette.push.device';
const STATE_KEY = ['push'] as const;

/** The id the server gave to this browser when it subscribed (kept here: the server never tells an address back). */
export function thisDeviceId(): string | null {
  try {
    return localStorage.getItem(THIS_DEVICE_KEY);
  } catch {
    return null;
  }
}

function rememberDevice(id: string | null) {
  try {
    if (id) localStorage.setItem(THIS_DEVICE_KEY, id);
    else localStorage.removeItem(THIS_DEVICE_KEY);
  } catch {
    // no storage: the device is found by its subscription in the browser
  }
}

/** Whether the browser can do Web Push at all. */
export function pushSupported(): boolean {
  return (
    typeof navigator !== 'undefined' &&
    'serviceWorker' in navigator &&
    typeof PushManager !== 'undefined' &&
    typeof Notification !== 'undefined'
  );
}

export function usePushState() {
  return useQuery({
    queryKey: STATE_KEY,
    queryFn: ({ signal }) => apiGet<PushState>('/api/v1/push', signal),
  });
}

function keyBytes(base64Url: string): Uint8Array<ArrayBuffer> {
  const padded = base64Url
    .replace(/-/g, '+')
    .replace(/_/g, '/')
    .padEnd(Math.ceil(base64Url.length / 4) * 4, '=');
  const raw = atob(padded);
  const bytes = new Uint8Array(new ArrayBuffer(raw.length));
  for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
  return bytes;
}

/** What the user's browser is, in a few words, so that devices can be told apart in the list. */
export function deviceLabel(): string {
  const agent = navigator.userAgent;
  const browser = /Edg\//.test(agent)
    ? 'Edge'
    : /OPR\//.test(agent)
      ? 'Opera'
      : /Firefox\//.test(agent)
        ? 'Firefox'
        : /Chrome\//.test(agent)
          ? 'Chrome'
          : /Safari\//.test(agent)
            ? 'Safari'
            : '';
  const system = /Android/.test(agent)
    ? 'Android'
    : /iPhone|iPad/.test(agent)
      ? 'iOS'
      : /Windows/.test(agent)
        ? 'Windows'
        : /Mac OS/.test(agent)
          ? 'macOS'
          : /Linux/.test(agent)
            ? 'Linux'
            : '';
  return [browser, system].filter(Boolean).join(' · ');
}

/** Tells the service worker the language of the application, so that its notification speaks it. */
export async function syncPushLanguage(): Promise<void> {
  if (!('serviceWorker' in navigator)) return;
  const registration = await navigator.serviceWorker.ready;
  registration.active?.postMessage({ type: 'SET_LANGUAGE', language: i18n.language });
}

/** Subscribes this browser: the permission (the caller asked for it), the browser's subscription, then the server. */
export function useSubscribePush() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: async (publicKey: string) => {
      const registration = await navigator.serviceWorker.ready;
      const subscription =
        (await registration.pushManager.getSubscription()) ??
        (await registration.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: keyBytes(publicKey),
        }));
      const json = subscription.toJSON();
      const device = await apiPost<PushDevice>('/api/v1/push/subscriptions', {
        endpoint: json.endpoint,
        p256dh: json.keys?.p256dh,
        auth: json.keys?.auth,
        label: deviceLabel(),
      });
      rememberDevice(device.id);
      await syncPushLanguage();
      return device;
    },
    onSuccess: () => client.invalidateQueries({ queryKey: STATE_KEY }),
  });
}

/** Removes a device from the server; for this browser also takes its subscription back from the browser's push service. */
export function useRemovePushDevice() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: async (id: string) => {
      await apiRequest<void>('DELETE', `/api/v1/push/subscriptions/${encodeURIComponent(id)}`);
      if (id === thisDeviceId()) {
        rememberDevice(null);
        const registration = await navigator.serviceWorker.ready;
        await (await registration.pushManager.getSubscription())?.unsubscribe();
      }
    },
    onSuccess: () => client.invalidateQueries({ queryKey: STATE_KEY }),
  });
}
