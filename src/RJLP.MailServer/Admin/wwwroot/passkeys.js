// Passkeys (Web Authentication): signing in with one, and managing one's own. Used by both kinds of page.
import { h, say, button, field, input, password, panel, table, when } from './ui.js';

const bytes = text => Uint8Array.from(atob(text.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0));
const text = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
export const passkeysWork = () => Boolean(window.PublicKeyCredential);

const explain = error => error.name === 'NotAllowedError' ? 'Cancelled.' : error.name === 'SecurityError'
  ? 'Passkeys need the page to be opened by a host name with a trusted certificate, not an IP address.'
  : error.message;

// The button on a sign-in screen.
export const passkeyButton = (api, then, query = '') => passkeysWork() && button('Sign in with a passkey', async () => {
  try {
    say('');
    const { challenge } = await api('POST', '/passkey/challenge');
    const used = await navigator.credentials.get({ publicKey: { challenge: bytes(challenge), userVerification: 'required' } });
    await api('POST', '/passkey/login' + (typeof query === 'function' ? query() : query), { id: used.id, clientData: text(used.response.clientDataJSON),
      authenticatorData: text(used.response.authenticatorData), signature: text(used.response.signature) });
    await then();
  } catch (error) { say(explain(error), true); }
});

// The list of one's own passkeys, with adding and removing. "label" is shown by the device next to the key.
export async function passkeyPanel(api, label) {
  const keys = await api('GET', '/passkeys');
  const area = h('div');
  const at = ticks => when(new Date((ticks - 621355968000000000) / 10000).toISOString());
  const redraw = async () => area.replaceChildren(await passkeyPanel(api, label));
  const name = input('', { maxLength: 60, placeholder: 'Such as Work laptop' });
  const secret = password();
  secret.autocomplete = 'current-password';
  secret.required = true;
  secret.minLength = 0;
  const add = async () => {
    try {
      say('');
      const { challenge, user } = await api('POST', '/passkeys/challenge');
      const made = await navigator.credentials.create({ publicKey: {
        rp: { name: 'RJLP-Mail Server' }, challenge: bytes(challenge),
        user: { id: new TextEncoder().encode(user), name: label, displayName: label },
        pubKeyCredParams: [{ type: 'public-key', alg: -7 }, { type: 'public-key', alg: -257 }],
        authenticatorSelection: { residentKey: 'required', userVerification: 'required' }, attestation: 'none'
      } });
      await api('POST', '/passkeys', { name: name.value, password: secret.value, clientData: text(made.response.clientDataJSON),
        authenticatorData: text(made.response.getAuthenticatorData()), publicKey: text(made.response.getPublicKey()),
        algorithm: made.response.getPublicKeyAlgorithm() });
      await redraw();
      say('Passkey added.');
    } catch (error) { say(explain(error), true); }
  };
  area.append(panel('Passkeys',
    h('p', { class: 'muted' }, 'Sign in with Windows Hello, a phone or a security key instead of a password and code.'),
    keys.length > 0 && table(['Name', 'Site', 'Added', 'Last used', ''], keys.map(k => [k.name, k.site, at(k.created),
      k.lastUsed ? at(k.lastUsed) : 'Never', button('Remove', async () => {
        if (!confirm(`Remove the passkey "${k.name}"?`)) return;
        try { await api('DELETE', `/passkeys/${k.id}`); await redraw(); } catch (error) { say(error.message, true); }
      }, 'danger')])),
    passkeysWork() ? h('form', { onsubmit: e => { e.preventDefault(); add(); } }, field('Name for the new passkey', name),
      field('Your password', secret), h('div', { class: 'actions' }, h('button', { class: 'primary' }, 'Add a passkey')))
      : h('p', { class: 'muted' }, 'This browser cannot make passkeys here.')));
  return area;
}
