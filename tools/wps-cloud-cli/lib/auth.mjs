import { createHash, createPrivateKey, createPublicKey, generateKeyPairSync, randomBytes, sign } from 'node:crypto';

export function createIdentity() {
  const { privateKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  return {
    privateKeyPem: privateKey.export({ type: 'pkcs8', format: 'pem' }),
    pkce: createPkce(),
  };
}

export function createPkce() {
  const verifier = randomBytes(32).toString('base64url');
  return { verifier, challenge: createHash('sha256').update(verifier).digest('base64url') };
}

export function publicKeyValue(privateKeyPem) {
  const key = createPublicKey(privateKeyPem).export({ format: 'jwk' });
  // Qt's QJsonObject serializes keys in lexical order. Encoding the JSON as well
  // as its coordinates follows KECDSACrypto's observed public_key representation.
  return Buffer.from(JSON.stringify({ crv: 'P-256', kty: 'EC', x: key.x, y: key.y })).toString('base64url');
}

export function signMessage(privateKeyPem, message) {
  const key = createPrivateKey(privateKeyPem);
  if (key.asymmetricKeyType !== 'ec' || key.asymmetricKeyDetails?.namedCurve !== 'prime256v1') {
    throw new Error('签名密钥必须是 P-256 EC 私钥');
  }
  return sign('sha256', Buffer.from(message), { key, dsaEncoding: 'ieee-p1363' }).toString('base64url');
}

export function signPop(privateKeyPem, { method, uri, cv, now = Math.floor(Date.now() / 1000) }) {
  if (!cv || !uri || !method) throw new Error('PoP 需要 method、uri 和 cv');
  const header = Buffer.from(JSON.stringify({ alg: 'ES256', typ: 'JWT' })).toString('base64url');
  const payload = Buffer.from(JSON.stringify({ cv, htm: method.toUpperCase(), htu: uri, iat: now })).toString('base64url');
  const input = `${header}.${payload}`;
  return `${input}.${signMessage(privateKeyPem, input)}`;
}

export function tokenBody(session, code) {
  if (!code || !session.pkce?.verifier) throw new Error('需要授权码和配套的 PKCE verifier；先执行 pkce 或 grant-code');
  return {
    grant_type: 'authorization_code',
    code,
    code_verifier: session.pkce.verifier,
    public_key: publicKeyValue(session.privateKeyPem),
    code_sign: signMessage(session.privateKeyPem, code),
  };
}
