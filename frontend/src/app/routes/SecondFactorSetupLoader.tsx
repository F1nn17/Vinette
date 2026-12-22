import { lazy } from 'react';

/** The setup of the second step, loaded on its first show (with the settings screens, in one file: see `SecondaryPages`). */
export const SecondFactorSetupLoader = lazy(async () => ({
  default: (await import('./SecondaryPages')).SecondFactorSetup,
}));
