# Your account

In the browser, click your name in the top bar.

In the [Windows client](windows-client.md), click your name, then **Kontoeinstellungen** (account settings). There you choose the language of the descriptions. You change your password, the two-factor sign-in and passkeys only in the browser: **Im Web öffnen** (open on the web) takes you there, and the first time you sign in there. **Abmelden** (sign out) is under your name too.

## Language of the descriptions

Choose German or English. This affects only the descriptions of the games, the app itself stays in German. If a text is missing in your language, you see the other one. The choice belongs to your account, so it applies everywhere.

## Change your password

Enter the current and the new one, with at least 10 characters. All other devices are signed out, also [connected PCs](install-from-web.md#your-pcs).

## Two-factor sign-in

With it, your password alone is no longer enough: signing in also takes a code from an app on your phone. It is optional, and you need an authenticator app, for example Aegis, 2FAS, Google Authenticator or the one in your password manager. It works without HTTPS too.

1. Under **Zwei-Faktor-Anmeldung**, click **Einrichten** (set up).
2. Scan the QR code with the app, or type in the key below it.
3. Enter the code that the app shows, and your password. Then click **Einschalten** (turn on).
4. Save the ten recovery codes, for example in your password manager or on paper. They are shown only this once.

From then on, the browser and the Windows client ask for a code after your password. Devices that are already signed in stay signed in. To sign them out, change your password.

**Lost your phone?** Click **Wiederherstellungscode verwenden** (use a recovery code) when signing in. Each of them works once. In your account you see how many are left, and create new ones, which replaces the old. Without recovery codes, ask an admin to [reset it](../admin/users.md#lost-phone).

If a code is never accepted, check that phone and server show the same time. Codes depend on it.

## Passkeys

With a passkey you sign in with the fingerprint, face or PIN of your device, without typing a password or code. It is kept by your phone, your computer, your password manager or a security key. You can have several.

1. Under **Passkeys**, click **Passkey hinzufügen** (add).
2. Enter your password, a code if you use the two-factor sign-in, and a name that tells you later which one it is.
3. Your browser asks where to keep the passkey and for your fingerprint, face or PIN.

From then on, **Mit Passkey anmelden** on the sign-in page is enough. It counts as both factors, so no code is asked. Your password stays valid. The Windows client does not know passkeys: sign in there with your password, and a code if you use one.

Passkeys have two conditions, set by the browsers: the address starts with `https://`, and it has a name, not an IP address such as `192.168.1.20`. If they are not met, your account page says so. A passkey belongs to the address where you made it. Under another address, it does not work.

If you lose a device, delete its passkey in your account. Changing the password does not do that.

## Delete your account

Only an admin can do that, under **Verwaltung** > **Nutzer**. Installed games stay on your computer.
