/** Why something with S/MIME did not work, in terms the screen can explain (VIN-270). */
export type SmimeErrorKind =
  /** The file is not a PKCS#12 file, or is damaged. */
  | 'badFile'
  /** The password does not open the file. */
  | 'badPassword'
  /** The file is protected the old way (3DES, RC2, RC4), which the browser cannot open. */
  | 'legacy'
  /** The key is not an RSA key. */
  | 'notRsa'
  /** The file holds no key, or no certificate for the key. */
  | 'noCertificate'
  /** The message is not for this certificate. */
  | 'notForYou'
  /** The message cannot be opened (wrong key, damaged, or protected the old way). */
  | 'cannotDecrypt'
  /** The certificate is not valid now, or does not name the address that writes. */
  | 'certificate';

export class SmimeError extends Error {
  constructor(readonly kind: SmimeErrorKind) {
    super(kind);
    this.name = 'SmimeError';
  }
}
