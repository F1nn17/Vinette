// The screens that are not needed at the start (VIN-279): one file, so that the first visit to any of them loads them together.
// Splitting each into a file of its own made the whole bigger (every file is compressed alone and repeats its imports).
export { ContactsPage } from './ContactsPage';
export { FiltersPage } from './FiltersPage';
export { ScheduledPage } from './ScheduledPage';
export { SettingsPage } from './SettingsPage';
// The setup of the second step that the hardened profile asks for (VIN-305): it shares the card with the settings, so it goes in the same file.
export { SecondFactorSetup } from '@/features/auth/SecondFactorSetup';
