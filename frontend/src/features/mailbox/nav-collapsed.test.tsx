import { act, renderHook } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { NAV_COLLAPSED_KEY, setNavCollapsed, useNavCollapsed } from './nav-collapsed';

afterEach(() => {
  setNavCollapsed(false);
  localStorage.clear();
});

describe('useNavCollapsed', () => {
  it('is unfolded by default', () => {
    const { result } = renderHook(() => useNavCollapsed());
    expect(result.current).toBe(false);
  });

  it('follows the choice and keeps it in this browser', () => {
    const { result } = renderHook(() => useNavCollapsed());
    act(() => setNavCollapsed(true));
    expect(result.current).toBe(true);
    expect(localStorage.getItem(NAV_COLLAPSED_KEY)).toBe('1');
    act(() => setNavCollapsed(false));
    expect(result.current).toBe(false);
    expect(localStorage.getItem(NAV_COLLAPSED_KEY)).toBeNull();
  });

  it('reads a choice saved earlier', () => {
    localStorage.setItem(NAV_COLLAPSED_KEY, '1');
    const { result } = renderHook(() => useNavCollapsed());
    expect(result.current).toBe(true);
  });
});
