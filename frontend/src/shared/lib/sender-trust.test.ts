import { describe, expect, it } from 'vitest';
import { answersGoElsewhere, domainOf, looksLikeAddress, replyTargets } from './sender-trust';

const anna = { name: 'Анна', address: 'anna@example.org' };
const evil = { name: '', address: 'cfo@evil.example' };
const me = { name: 'Я', address: 'me@vinette.test' };

describe('sender trust', () => {
  it('takes the domain of an address in lower case', () => {
    expect(domainOf('Anna@Example.ORG')).toBe('example.org');
    expect(domainOf('no-at-sign')).toBeNull();
    expect(domainOf('trailing@')).toBeNull();
    expect(domainOf(null)).toBeNull();
  });

  it('reads a name that carries an address or brackets as an attempt to look like another sender', () => {
    expect(looksLikeAddress('PayPal <service@paypal.com>')).toBe(true);
    expect(looksLikeAddress('service@paypal.com')).toBe(true);
    expect(looksLikeAddress('Анна Смирнова')).toBe(false);
    expect(looksLikeAddress("O'Brien, Pat")).toBe(false);
    expect(looksLikeAddress('')).toBe(false);
  });

  it('answers where the sender asked, else to the sender', () => {
    expect(replyTargets({ from: anna, to: [me], replyTo: [evil] }, me.address)).toEqual([evil]);
    expect(replyTargets({ from: anna, to: [me], replyTo: [] }, me.address)).toEqual([anna]);
  });

  it('answers the people a message went to when the mailbox wrote it, and never to itself', () => {
    expect(replyTargets({ from: me, to: [anna, me], replyTo: [] }, 'ME@vinette.test')).toEqual([
      anna,
    ]);
    expect(replyTargets({ from: anna, to: [me], replyTo: [me] }, me.address)).toEqual([]);
  });

  it('warns when an answer would leave the sender’s domain, and only then', () => {
    expect(answersGoElsewhere(anna, [evil])).toBe(true);
    expect(answersGoElsewhere(anna, [{ name: '', address: 'ANNA.PRIVATE@Example.org' }])).toBe(
      false,
    );
    expect(answersGoElsewhere(anna, [])).toBe(false);
    expect(answersGoElsewhere(null, [evil])).toBe(true); // nobody to compare with
  });
});
