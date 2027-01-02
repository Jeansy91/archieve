# Users and invitations

## Invite somebody

1. Open **Verwaltung** > **Nutzer** (users).
2. Click **Einladungslink erstellen** and send the link. It is shown only once.

The link is valid for 7 days and for exactly one account. You can withdraw it with **Zurückziehen** as long as nobody has used it.

![Users and open invitations](../screenshots/users-light.webp)

## Rights

| | User | Admin |
|---|---|---|
| See, download and install all games in the library | yes | yes |
| Change their own password, [two-factor sign-in](../user/account.md#two-factor-sign-in), [passkeys](../user/account.md#passkeys) and language | yes | yes |
| [Wish for games](../user/wishes.md) | yes | yes |
| Read the folders, edit and release games, matching, AI, decide about wishes | no | yes |
| Invite, delete and promote others, reset their two-factor sign-in | no | yes |

Everybody sees the same library. Admins edit and manage in the browser only, under **Verwaltung**, the Windows client does not show these functions.

**Zum Admin machen** makes somebody an admin, **Adminrechte entziehen** takes it back. You cannot delete yourself or take your own rights away.

## Forgotten password

There is no reset yet. Delete the account and send a new invitation. Only the password, the language and their wishes are lost, because nothing else depends on an account.

If the only admin has forgotten the password: [start over](troubleshooting.md#the-only-admin-has-forgotten-the-password).

## Lost phone

Who has turned on the two-factor sign-in carries the mark **2FA** in the list. If their phone and recovery codes are gone, click **2FA zurücksetzen** (reset). Their password is then enough again, and they can set it up anew. Passkeys stay as they are, the person deletes the one of the lost phone in their account. Make sure first that the request really comes from them.

If you are the only admin, reset your own [on the server](troubleshooting.md#the-only-admin-has-lost-the-phone).
