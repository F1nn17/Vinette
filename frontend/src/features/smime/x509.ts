import {
  Asn1Error,
  bigIntOf,
  bytesEqual,
  expectSequence,
  isContext,
  isUniversal,
  magnitude,
  octetContent,
  oidOf,
  parse,
  type Asn1,
} from './asn1';

export interface Certificate {
  der: Uint8Array;
  /** The issuer name as it is written in the certificate (compared byte for byte, as RFC 5652 asks of an issuer and serial number). */
  issuer: Uint8Array;
  /** The serial number, without sign padding. */
  serial: Uint8Array;
  /** The serial number element as written in the certificate, to be copied into a signature. */
  serialDer: Uint8Array;
  notBefore: Date;
  notAfter: Date;
  /** The RSA modulus and exponent (without sign padding), or null for a key of another kind. */
  modulus: Uint8Array | null;
  exponent: Uint8Array | null;
  subjectKeyId: Uint8Array | null;
  /** Mail addresses the certificate names (the alternative names and the address in the subject), lower case. */
  emails: string[];
  commonName: string;
}

const OID_COMMON_NAME = '2.5.4.3';
const OID_EMAIL = '1.2.840.113549.1.9.1';
const OID_RSA = '1.2.840.113549.1.1.1';
const OID_SAN = '2.5.29.17';
const OID_SKI = '2.5.29.14';

function text(n: Asn1): string {
  switch (n.tag) {
    case 30: {
      let out = '';
      for (let i = 0; i + 1 < n.value.length; i += 2)
        out += String.fromCharCode((n.value[i]! << 8) | n.value[i + 1]!);
      return out;
    }
    case 12:
      return new TextDecoder('utf-8').decode(n.value);
    default:
      return new TextDecoder('latin1').decode(n.value);
  }
}

function time(n: Asn1 | undefined): Date {
  if (!n || n.cls !== 0 || (n.tag !== 23 && n.tag !== 24))
    throw new Asn1Error('a time is expected');
  const s = new TextDecoder().decode(n.value);
  const m = (
    n.tag === 23
      ? /^(\d{2})(\d{2})(\d{2})(\d{2})(\d{2})(\d{2})?Z$/
      : /^(\d{4})(\d{2})(\d{2})(\d{2})(\d{2})(\d{2})?Z$/
  ).exec(s);
  if (!m) throw new Asn1Error('bad time');
  let year = Number(m[1]);
  if (n.tag === 23) year += year >= 50 ? 1900 : 2000;
  return new Date(
    Date.UTC(year, Number(m[2]) - 1, Number(m[3]), Number(m[4]), Number(m[5]), Number(m[6] ?? 0)),
  );
}

/** Reads what S/MIME needs from an X.509 certificate. Nothing about the certificate is trusted here: it is only read. */
export function parseCertificate(der: Uint8Array): Certificate {
  const cert = expectSequence(parse(der));
  const tbs = expectSequence(cert.children[0]);
  let i = 0;
  if (tbs.children[0] && isContext(tbs.children[0], 0)) i++;
  const serialNode = tbs.children[i++];
  if (!serialNode || !isUniversal(serialNode, 2)) throw new Asn1Error('no serial number');
  i++; // signature algorithm
  const issuer = tbs.children[i++];
  const validity = expectSequence(tbs.children[i++]);
  const subject = tbs.children[i++];
  const spki = expectSequence(tbs.children[i++]);
  if (!issuer || !subject) throw new Asn1Error('no names');

  let modulus: Uint8Array | null = null;
  let exponent: Uint8Array | null = null;
  if (oidOf(expectSequence(spki.children[0]).children[0]) === OID_RSA && spki.children[1]) {
    const bits = spki.children[1].value; // first byte: unused bits
    const rsa = expectSequence(parse(bits.subarray(1)));
    modulus = magnitude(rsa.children[0]!.value);
    exponent = magnitude(rsa.children[1]!.value);
  }

  const emails: string[] = [];
  let commonName = '';
  for (const rdn of subject.children) {
    for (const attribute of rdn.children) {
      const oid = oidOf(attribute.children[0]);
      const value = attribute.children[1];
      if (!value) continue;
      if (oid === OID_EMAIL) emails.push(text(value).toLowerCase());
      if (oid === OID_COMMON_NAME && commonName === '') commonName = text(value);
    }
  }

  let subjectKeyId: Uint8Array | null = null;
  const extensions = tbs.children.slice(i).find((n) => isContext(n, 3));
  for (const extension of extensions?.children[0]?.children ?? []) {
    const oid = oidOf(extension.children[0]);
    const body = extension.children[extension.children.length - 1];
    if (!body) continue;
    const inner = parse(octetContent(body));
    if (oid === OID_SAN) {
      for (const name of inner.children) {
        if (isContext(name, 1)) emails.push(new TextDecoder().decode(name.value).toLowerCase());
      }
    } else if (oid === OID_SKI && isUniversal(inner, 4)) {
      subjectKeyId = inner.value;
    }
  }

  return {
    der,
    issuer: issuer.raw,
    serial: magnitude(serialNode.value),
    serialDer: serialNode.raw,
    notBefore: time(validity.children[0]),
    notAfter: time(validity.children[1]),
    modulus,
    exponent,
    subjectKeyId,
    emails: [...new Set(emails)],
    commonName,
  };
}

/** Whether `a` and `b` are the same RSA public key. */
export function sameRsaKey(cert: Certificate, modulus: Uint8Array): boolean {
  return cert.modulus !== null && bytesEqual(cert.modulus, magnitude(modulus));
}

export { bigIntOf };
