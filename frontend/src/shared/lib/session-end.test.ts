import { describe, expect, it, vi } from 'vitest';
import { onSessionEnd, sessionEnded } from './session-end';

describe('session end', () => {
  it('calls everyone who asked, and not the one who stopped', () => {
    const kept = vi.fn();
    const stopped = vi.fn();
    const stopKept = onSessionEnd(kept);
    onSessionEnd(stopped)();
    sessionEnded();
    expect(kept).toHaveBeenCalledTimes(1);
    expect(stopped).not.toHaveBeenCalled();
    stopKept();
  });
});
