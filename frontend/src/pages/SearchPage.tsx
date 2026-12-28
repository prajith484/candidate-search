import { useCallback, useEffect, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { useNavigate, useSearchParams } from 'react-router-dom';
import { logoutAccount } from '../api/auth';
import { searchCandidates } from '../api/candidates';
import type { CandidateSearchResponse } from '../api/candidates';
import { ApiError, NetworkError } from '../api/client';
import { clearSession, getRefreshToken } from '../auth/session';
import { dash, formatDate } from '../lib/format';
import {
  EDUCATIONS,
  EMPTY_SEARCH_FORM,
  GENDERS,
  PAGE_SIZES,
  parseSearchForm,
  toSearchParams,
  validateSearchForm,
} from '../lib/searchParams';
import type { Education, SearchForm, SortDirection, SortField } from '../lib/searchParams';

const DEBOUNCE_MS = 400;

function readableError(error: unknown): string {
  if (error instanceof ApiError) {
    const fieldMessages = Object.values(error.errors).flat();
    return fieldMessages.length > 0 ? fieldMessages.join(' ') : error.message;
  }
  if (error instanceof NetworkError) return error.message;
  return 'Something went wrong while loading candidates. Please try again.';
}

export default function SearchPage() {
  const navigate = useNavigate();
  const [searchParams, setSearchParams] = useSearchParams();

  // The URL query string is the source of truth for the search that is currently applied.
  // The form below is a draft; valid changes are debounced into the URL, which triggers a fetch.
  const appliedQuery = searchParams.toString();

  const [form, setForm] = useState<SearchForm>(() => parseSearchForm(searchParams));
  const [fieldErrors, setFieldErrors] = useState<Record<string, string>>({});
  const [result, setResult] = useState<CandidateSearchResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [reloadKey, setReloadKey] = useState(0);
  const [loggingOut, setLoggingOut] = useState(false);

  const commitTimer = useRef<number | null>(null);
  const appliedQueryRef = useRef(appliedQuery);
  appliedQueryRef.current = appliedQuery;

  // Keep the draft in sync when the URL changes (our own commits, back/forward, bookmarks).
  useEffect(() => {
    setForm(parseSearchForm(new URLSearchParams(appliedQuery)));
    setFieldErrors({});
  }, [appliedQuery]);

  useEffect(
    () => () => {
      if (commitTimer.current !== null) window.clearTimeout(commitTimer.current);
    },
    [],
  );

  // Fetch whenever the applied query changes or Retry is clicked.
  useEffect(() => {
    const controller = new AbortController();
    const params = new URLSearchParams(appliedQuery);
    setLoading(true);
    setError('');

    searchCandidates(params, controller.signal)
      .then((data) => {
        setResult(data);
        setLoading(false);

        // If the URL points past the last page (for example an old bookmark), move to the last page.
        const requestedPage = Number(params.get('page') ?? '1');
        if (data.items.length === 0 && data.totalCount > 0 && requestedPage > data.totalPages) {
          const next = new URLSearchParams(appliedQuery);
          next.set('page', String(Math.max(data.totalPages, 1)));
          setSearchParams(next, { replace: true });
        }
      })
      .catch((err: unknown) => {
        if (err instanceof DOMException && err.name === 'AbortError') return;
        setLoading(false);
        if (err instanceof ApiError && err.status === 401) {
          clearSession();
          navigate('/login', {
            replace: true,
            state: { message: 'Your session has expired. Please log in again.', kind: 'info' },
          });
          return;
        }
        setError(readableError(err));
      });

    return () => controller.abort();
    // setSearchParams and navigate are intentionally not dependencies: the effect should only run
    // when the applied query or reloadKey changes.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [appliedQuery, reloadKey]);

  const applyForm = useCallback(
    (next: SearchForm) => {
      const params = toSearchParams(next);
      if (params.toString() === appliedQueryRef.current) {
        // Same query (for example Search clicked again): refetch and retry after an error.
        setReloadKey((key) => key + 1);
      } else {
        setSearchParams(params, { replace: true });
      }
    },
    [setSearchParams],
  );

  function scheduleCommit(next: SearchForm, immediate: boolean) {
    if (commitTimer.current !== null) {
      window.clearTimeout(commitTimer.current);
      commitTimer.current = null;
    }

    const errors = validateSearchForm(next);
    setFieldErrors(errors);
    if (Object.keys(errors).length > 0) return;

    if (immediate) {
      applyForm(next);
    } else {
      commitTimer.current = window.setTimeout(() => {
        commitTimer.current = null;
        applyForm(next);
      }, DEBOUNCE_MS);
    }
  }

  function updateForm(changes: Partial<SearchForm>, options: { immediate?: boolean } = {}) {
    // Any filter, sort or page-size change starts a new search from page 1.
    const next: SearchForm = { ...form, ...changes, page: 1 };
    setForm(next);
    scheduleCommit(next, options.immediate ?? false);
  }

  function toggleEducation(education: Education) {
    const selected = form.education.includes(education)
      ? form.education.filter((item) => item !== education)
      : EDUCATIONS.filter((item) => item === education || form.education.includes(item));
    updateForm({ education: selected });
  }

  function handleSearch(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const next: SearchForm = { ...form, page: 1 };
    setForm(next);
    scheduleCommit(next, true);
  }

  function handleReset() {
    if (commitTimer.current !== null) {
      window.clearTimeout(commitTimer.current);
      commitTimer.current = null;
    }
    const next: SearchForm = { ...EMPTY_SEARCH_FORM, education: [] };
    setForm(next);
    setFieldErrors({});
    const params = toSearchParams(next);
    if (params.toString() === appliedQueryRef.current) {
      setReloadKey((key) => key + 1);
    } else {
      setSearchParams(params, { replace: true });
    }
  }

  function goToPage(target: number) {
    if (target < 1) return;
    if (commitTimer.current !== null) {
      window.clearTimeout(commitTimer.current);
      commitTimer.current = null;
    }
    // Paging applies to the search currently in the URL, not to uncommitted draft edits.
    const next: SearchForm = {
      ...parseSearchForm(new URLSearchParams(appliedQueryRef.current)),
      page: target,
    };
    setForm(next);
    setFieldErrors({});
    setSearchParams(toSearchParams(next), { replace: true });
  }

  async function handleLogout() {
    if (loggingOut) return;
    setLoggingOut(true);
    try {
      await logoutAccount(getRefreshToken());
    } finally {
      clearSession();
      navigate('/login', { replace: true });
    }
  }

  const currentPage = result?.page ?? 1;
  const totalPages = result?.totalPages ?? 0;
  const lastPage = Math.max(totalPages, 1);

  return (
    <div className="app-shell">
      <header className="app-header">
        <div className="app-header-inner">
          <span className="brand-mark">Candidate Search</span>
          <button type="button" className="btn btn-secondary" onClick={handleLogout} disabled={loggingOut}>
            {loggingOut ? 'Logging out…' : 'Logout'}
          </button>
        </div>
      </header>

      <main className="content">
        <section className="panel filter-panel" aria-label="Candidate filters">
          <form onSubmit={handleSearch} noValidate>
            <div className="filters-grid">
              <div className="field">
                <label htmlFor="minAge">Min age</label>
                <input
                  id="minAge"
                  type="number"
                  min={0}
                  max={120}
                  step={1}
                  inputMode="numeric"
                  value={form.minAge}
                  onChange={(event) => updateForm({ minAge: event.target.value })}
                  aria-invalid={Boolean(fieldErrors.minAge)}
                />
                {fieldErrors.minAge && <p className="field-error">{fieldErrors.minAge}</p>}
              </div>

              <div className="field">
                <label htmlFor="maxAge">Max age</label>
                <input
                  id="maxAge"
                  type="number"
                  min={0}
                  max={120}
                  step={1}
                  inputMode="numeric"
                  value={form.maxAge}
                  onChange={(event) => updateForm({ maxAge: event.target.value })}
                  aria-invalid={Boolean(fieldErrors.maxAge)}
                />
                {fieldErrors.maxAge && <p className="field-error">{fieldErrors.maxAge}</p>}
              </div>

              <div className="field">
                <label htmlFor="gender">Gender</label>
                <select
                  id="gender"
                  value={form.gender}
                  onChange={(event) => updateForm({ gender: event.target.value as SearchForm['gender'] })}
                >
                  <option value="">Any</option>
                  {GENDERS.map((gender) => (
                    <option key={gender} value={gender}>
                      {gender}
                    </option>
                  ))}
                </select>
              </div>

              <div className="field field-wide">
                <label htmlFor="location">Location</label>
                <input
                  id="location"
                  type="text"
                  placeholder="e.g. Pune, India"
                  maxLength={200}
                  value={form.location}
                  onChange={(event) => updateForm({ location: event.target.value })}
                  aria-invalid={Boolean(fieldErrors.location)}
                />
                {fieldErrors.location && <p className="field-error">{fieldErrors.location}</p>}
              </div>

              <fieldset className="field field-wide education-field">
                <legend>Education</legend>
                <div className="checkbox-row">
                  {EDUCATIONS.map((education) => (
                    <label key={education} className="checkbox-label">
                      <input
                        type="checkbox"
                        checked={form.education.includes(education)}
                        onChange={() => toggleEducation(education)}
                      />
                      {education}
                    </label>
                  ))}
                </div>
              </fieldset>

              <div className="field">
                <label htmlFor="createdFrom">Created from</label>
                <input
                  id="createdFrom"
                  type="date"
                  value={form.createdFrom}
                  onChange={(event) => updateForm({ createdFrom: event.target.value })}
                  aria-invalid={Boolean(fieldErrors.createdFrom)}
                />
                {fieldErrors.createdFrom && <p className="field-error">{fieldErrors.createdFrom}</p>}
              </div>

              <div className="field">
                <label htmlFor="createdTo">Created to</label>
                <input
                  id="createdTo"
                  type="date"
                  value={form.createdTo}
                  onChange={(event) => updateForm({ createdTo: event.target.value })}
                  aria-invalid={Boolean(fieldErrors.createdTo)}
                />
                {fieldErrors.createdTo && <p className="field-error">{fieldErrors.createdTo}</p>}
              </div>

              <div className="field">
                <label htmlFor="lastLoginFrom">Last login from</label>
                <input
                  id="lastLoginFrom"
                  type="date"
                  value={form.lastLoginFrom}
                  onChange={(event) => updateForm({ lastLoginFrom: event.target.value })}
                  aria-invalid={Boolean(fieldErrors.lastLoginFrom)}
                />
                {fieldErrors.lastLoginFrom && <p className="field-error">{fieldErrors.lastLoginFrom}</p>}
              </div>

              <div className="field">
                <label htmlFor="lastLoginTo">Last login to</label>
                <input
                  id="lastLoginTo"
                  type="date"
                  value={form.lastLoginTo}
                  onChange={(event) => updateForm({ lastLoginTo: event.target.value })}
                  aria-invalid={Boolean(fieldErrors.lastLoginTo)}
                />
                {fieldErrors.lastLoginTo && <p className="field-error">{fieldErrors.lastLoginTo}</p>}
              </div>
            </div>

            <div className="filter-actions">
              <div className="action-buttons">
                <button type="submit" className="btn btn-primary">
                  Search
                </button>
                <button type="button" className="btn btn-secondary" onClick={handleReset}>
                  Reset
                </button>
              </div>

              <div className="sort-controls">
                <div className="toolbar-group">
                  <label htmlFor="sortBy">Sort by</label>
                  <select
                    id="sortBy"
                    value={form.sortBy}
                    onChange={(event) =>
                      updateForm({ sortBy: event.target.value as SortField }, { immediate: true })
                    }
                  >
                    <option value="createdAt">Created date</option>
                    <option value="lastLoginAt">Last login</option>
                    <option value="age">Age</option>
                  </select>
                </div>
                <div className="toolbar-group">
                  <label htmlFor="sortDir">Order</label>
                  <select
                    id="sortDir"
                    value={form.sortDir}
                    onChange={(event) =>
                      updateForm({ sortDir: event.target.value as SortDirection }, { immediate: true })
                    }
                  >
                    <option value="desc">Descending</option>
                    <option value="asc">Ascending</option>
                  </select>
                </div>
              </div>
            </div>
          </form>
        </section>

        <section className="panel results-panel" aria-label="Search results" aria-busy={loading}>
          {error && (
            <div className="error-panel" role="alert">
              <p>{error}</p>
              <button type="button" className="btn btn-primary" onClick={() => setReloadKey((key) => key + 1)}>
                Retry
              </button>
            </div>
          )}

          {!error && !result && loading && (
            <div className="loading-panel" role="status">
              Loading candidates…
            </div>
          )}

          {!error && result && (
            <>
              <div className="results-meta">
                <span className="total-count">
                  {result.totalCount.toLocaleString()} {result.totalCount === 1 ? 'candidate' : 'candidates'}
                </span>
                <span className="loading-status" role="status" aria-live="polite">
                  {loading ? 'Loading…' : ''}
                </span>
              </div>

              {result.totalCount === 0 ? (
                <div className="empty-state">No candidates match your filters</div>
              ) : (
                <div className={`table-wrap${loading ? ' is-loading' : ''}`}>
                  <table>
                    <thead>
                      <tr>
                        <th scope="col">Name</th>
                        <th scope="col">Age</th>
                        <th scope="col">Gender</th>
                        <th scope="col">Education</th>
                        <th scope="col">Location</th>
                        <th scope="col">Created</th>
                        <th scope="col">Last login</th>
                      </tr>
                    </thead>
                    <tbody>
                      {result.items.map((item) => (
                        <tr key={item.id}>
                          <td>{dash(item.name)}</td>
                          <td>{item.age ?? '—'}</td>
                          <td>{dash(item.gender)}</td>
                          <td>{dash(item.education)}</td>
                          <td>{dash(item.location)}</td>
                          <td>{formatDate(item.createdAt)}</td>
                          <td>{item.lastLoginAt ? formatDate(item.lastLoginAt) : 'Never'}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}

              <div className="pagination">
                <div className="toolbar-group">
                  <label htmlFor="pageSize">Rows per page</label>
                  <select
                    id="pageSize"
                    value={form.pageSize}
                    onChange={(event) =>
                      updateForm(
                        { pageSize: Number(event.target.value) as SearchForm['pageSize'] },
                        { immediate: true },
                      )
                    }
                  >
                    {PAGE_SIZES.map((size) => (
                      <option key={size} value={size}>
                        {size}
                      </option>
                    ))}
                  </select>
                </div>

                <div className="pager">
                  <button
                    type="button"
                    className="btn btn-secondary"
                    onClick={() => goToPage(currentPage - 1)}
                    disabled={loading || currentPage <= 1}
                  >
                    Prev
                  </button>
                  <span className="page-indicator">
                    Page {currentPage} of {lastPage}
                  </span>
                  <button
                    type="button"
                    className="btn btn-secondary"
                    onClick={() => goToPage(currentPage + 1)}
                    disabled={loading || currentPage >= lastPage}
                  >
                    Next
                  </button>
                </div>
              </div>
            </>
          )}
        </section>
      </main>
    </div>
  );
}
