import { useState } from 'react';
import type { FormEvent } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { registerAccount } from '../api/auth';
import { ApiError, NetworkError } from '../api/client';

interface PasswordCheck {
  label: string;
  met: boolean;
}

function passwordChecks(password: string): PasswordCheck[] {
  const bytes = new TextEncoder().encode(password).length;
  return [
    { label: 'At least 8 characters', met: password.length >= 8 },
    { label: 'At most 72 bytes (UTF-8)', met: password.length > 0 && bytes <= 72 },
    { label: 'An uppercase letter', met: /\p{Lu}/u.test(password) },
    { label: 'A lowercase letter', met: /\p{Ll}/u.test(password) },
    { label: 'A number', met: /\p{Nd}/u.test(password) },
    { label: 'A special character', met: /[^\p{L}\p{N}]/u.test(password) },
  ];
}

// These messages mirror the API's validation rules.
function validateRegisterForm(email: string, password: string, confirmPassword: string, inviteCode: string) {
  const errors: Record<string, string> = {};
  const trimmedEmail = email.trim();
  if (!trimmedEmail) errors.email = 'Email is required.';
  else if (trimmedEmail.length > 254 || !/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(trimmedEmail)) {
    errors.email = 'Enter a valid email address.';
  }

  const passwordMessages: string[] = [];
  if (!password) {
    passwordMessages.push('Password is required.');
  } else {
    if (password.length < 8) passwordMessages.push('Password must be at least 8 characters long.');
    if (new TextEncoder().encode(password).length > 72) passwordMessages.push('Password must be at most 72 characters long.');
    if (!/\p{Lu}/u.test(password)) passwordMessages.push('Password must contain an uppercase letter.');
    if (!/\p{Ll}/u.test(password)) passwordMessages.push('Password must contain a lowercase letter.');
    if (!/\p{Nd}/u.test(password)) passwordMessages.push('Password must contain a number.');
    if (!/[^\p{L}\p{N}]/u.test(password)) passwordMessages.push('Password must contain a special character.');
  }
  if (passwordMessages.length > 0) errors.password = passwordMessages.join(' ');

  if (!confirmPassword) errors.confirmPassword = 'Please confirm your password.';
  else if (confirmPassword !== password) errors.confirmPassword = 'Passwords do not match.';

  if (!inviteCode.trim()) errors.inviteCode = 'Invite code is required.';

  return errors;
}

export default function RegisterPage() {
  const navigate = useNavigate();

  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [inviteCode, setInviteCode] = useState('');
  const [fieldErrors, setFieldErrors] = useState<Record<string, string>>({});
  const [formError, setFormError] = useState('');
  const [submitting, setSubmitting] = useState(false);

  const checks = passwordChecks(password);

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submitting) return;

    const errors = validateRegisterForm(email, password, confirmPassword, inviteCode);
    setFieldErrors(errors);
    setFormError('');
    if (Object.keys(errors).length > 0) return;

    setSubmitting(true);
    try {
      await registerAccount({ email: email.trim(), password, inviteCode: inviteCode.trim() });
      navigate('/login', {
        replace: true,
        state: { message: 'Account created. Please log in.', kind: 'success' },
      });
    } catch (error) {
      if (error instanceof ApiError) {
        const mapped: Record<string, string> = {};
        const otherMessages: string[] = [];
        for (const [field, messages] of Object.entries(error.errors)) {
          if (field === 'email' || field === 'password' || field === 'inviteCode') {
            mapped[field] = messages.join(' ');
          } else {
            otherMessages.push(...messages);
          }
        }
        if (Object.keys(mapped).length > 0) {
          setFieldErrors(mapped);
          if (otherMessages.length > 0) setFormError(otherMessages.join(' '));
        } else {
          setFormError(otherMessages.length > 0 ? otherMessages.join(' ') : error.message);
        }
      } else if (error instanceof NetworkError) {
        setFormError(error.message);
      } else {
        setFormError('Something went wrong. Please try again.');
      }
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <main className="auth-page">
      <section className="auth-card auth-card-wide">
        <p className="brand-mark">Candidate Search</p>
        <h1>Create an account</h1>
        <p className="muted">Use the invite code from your organization to join its workspace.</p>

        {formError && (
          <div className="banner banner-error" role="alert">
            {formError}
          </div>
        )}

        <form onSubmit={handleSubmit} noValidate>
          <div className="field">
            <label htmlFor="email">Email</label>
            <input
              id="email"
              name="email"
              type="email"
              autoComplete="email"
              value={email}
              onChange={(event) => setEmail(event.target.value)}
              disabled={submitting}
              aria-invalid={Boolean(fieldErrors.email)}
              aria-describedby={fieldErrors.email ? 'email-error' : undefined}
            />
            {fieldErrors.email && (
              <p className="field-error" id="email-error">
                {fieldErrors.email}
              </p>
            )}
          </div>

          <div className="field">
            <label htmlFor="password">Password</label>
            <input
              id="password"
              name="password"
              type="password"
              autoComplete="new-password"
              value={password}
              onChange={(event) => setPassword(event.target.value)}
              disabled={submitting}
              aria-invalid={Boolean(fieldErrors.password)}
              aria-describedby={fieldErrors.password ? 'password-error password-rules' : 'password-rules'}
            />
            <div className="password-rules" id="password-rules">
              <p className="password-rules-title">Password rules</p>
              <ul>
                {checks.map((check) => (
                  <li key={check.label} className={check.met ? 'rule-met' : undefined} data-met={check.met}>
                    <span aria-hidden="true">{check.met ? '✓' : '•'}</span> {check.label}
                  </li>
                ))}
              </ul>
            </div>
            {fieldErrors.password && (
              <p className="field-error" id="password-error">
                {fieldErrors.password}
              </p>
            )}
          </div>

          <div className="field">
            <label htmlFor="confirmPassword">Confirm password</label>
            <input
              id="confirmPassword"
              name="confirmPassword"
              type="password"
              autoComplete="new-password"
              value={confirmPassword}
              onChange={(event) => setConfirmPassword(event.target.value)}
              disabled={submitting}
              aria-invalid={Boolean(fieldErrors.confirmPassword)}
              aria-describedby={fieldErrors.confirmPassword ? 'confirm-password-error' : undefined}
            />
            {fieldErrors.confirmPassword && (
              <p className="field-error" id="confirm-password-error">
                {fieldErrors.confirmPassword}
              </p>
            )}
          </div>

          <div className="field">
            <label htmlFor="inviteCode">Invite code</label>
            <input
              id="inviteCode"
              name="inviteCode"
              type="text"
              autoComplete="off"
              placeholder="e.g. ACME-2026"
              value={inviteCode}
              onChange={(event) => setInviteCode(event.target.value)}
              disabled={submitting}
              aria-invalid={Boolean(fieldErrors.inviteCode)}
              aria-describedby={fieldErrors.inviteCode ? 'invite-code-error' : undefined}
            />
            {fieldErrors.inviteCode && (
              <p className="field-error" id="invite-code-error">
                {fieldErrors.inviteCode}
              </p>
            )}
          </div>

          <button type="submit" className="btn btn-primary btn-block" disabled={submitting}>
            {submitting ? 'Creating account…' : 'Create account'}
          </button>
        </form>

        <p className="auth-switch">
          Already have an account? <Link to="/login">Log in</Link>
        </p>
      </section>
    </main>
  );
}
