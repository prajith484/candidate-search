export const GENDERS = ['Female', 'Male', 'Other'] as const;
export const EDUCATIONS = ['B.Tech', 'M.Tech', 'MBA', 'MCA', 'PhD'] as const;
export const SORT_FIELDS = ['createdAt', 'lastLoginAt', 'age'] as const;
export const PAGE_SIZES = [10, 20, 50] as const;

export type SortField = (typeof SORT_FIELDS)[number];
export type SortDirection = 'asc' | 'desc';
export type Education = (typeof EDUCATIONS)[number];

export const DEFAULT_PAGE_SIZE = 10;

/** The search form. It is mirrored in the URL query string so searches can be refreshed, bookmarked and shared. */
export interface SearchForm {
  minAge: string;
  maxAge: string;
  gender: '' | (typeof GENDERS)[number];
  location: string;
  education: Education[];
  createdFrom: string;
  createdTo: string;
  lastLoginFrom: string;
  lastLoginTo: string;
  sortBy: SortField;
  sortDir: SortDirection;
  page: number;
  pageSize: (typeof PAGE_SIZES)[number];
}

export const EMPTY_SEARCH_FORM: SearchForm = {
  minAge: '',
  maxAge: '',
  gender: '',
  location: '',
  education: [],
  createdFrom: '',
  createdTo: '',
  lastLoginFrom: '',
  lastLoginTo: '',
  sortBy: 'createdAt',
  sortDir: 'desc',
  page: 1,
  pageSize: DEFAULT_PAGE_SIZE,
};

function first(params: URLSearchParams, key: string): string {
  return (params.get(key) ?? '').trim();
}

function parseAge(value: string): string {
  return /^\d{1,3}$/.test(value) ? value : '';
}

function parseDate(value: string): string {
  return /^\d{4}-\d{2}-\d{2}$/.test(value) ? value : '';
}

function isSortField(value: string): value is SortField {
  return (SORT_FIELDS as readonly string[]).includes(value);
}

/** Reads a form from URL parameters, falling back to defaults for missing or invalid values. */
export function parseSearchForm(params: URLSearchParams): SearchForm {
  const sortBy = first(params, 'sortBy');
  const sortDir = first(params, 'sortDir');
  const pageRaw = first(params, 'page');
  const pageSizeRaw = first(params, 'pageSize');
  const page = /^\d+$/.test(pageRaw) ? Number.parseInt(pageRaw, 10) : 1;
  const pageSize = /^\d+$/.test(pageSizeRaw) ? Number.parseInt(pageSizeRaw, 10) : DEFAULT_PAGE_SIZE;
  const gender = first(params, 'gender');
  const educationValues = params.getAll('education');

  return {
    minAge: parseAge(first(params, 'minAge')),
    maxAge: parseAge(first(params, 'maxAge')),
    gender: (GENDERS as readonly string[]).includes(gender) ? (gender as SearchForm['gender']) : '',
    location: first(params, 'location').slice(0, 200),
    education: EDUCATIONS.filter((education) => educationValues.includes(education)),
    createdFrom: parseDate(first(params, 'createdFrom')),
    createdTo: parseDate(first(params, 'createdTo')),
    lastLoginFrom: parseDate(first(params, 'lastLoginFrom')),
    lastLoginTo: parseDate(first(params, 'lastLoginTo')),
    sortBy: isSortField(sortBy) ? sortBy : 'createdAt',
    sortDir: sortDir === 'asc' ? 'asc' : 'desc',
    page: page >= 1 ? page : 1,
    pageSize: (PAGE_SIZES as readonly number[]).includes(pageSize)
      ? (pageSize as SearchForm['pageSize'])
      : DEFAULT_PAGE_SIZE,
  };
}

/** Serialises the form into API-compatible query parameters, omitting defaults to keep URLs clean. */
export function toSearchParams(form: SearchForm): URLSearchParams {
  const params = new URLSearchParams();

  if (form.minAge.trim()) params.set('minAge', form.minAge.trim());
  if (form.maxAge.trim()) params.set('maxAge', form.maxAge.trim());
  if (form.gender) params.set('gender', form.gender);
  if (form.location.trim()) params.set('location', form.location.trim());
  for (const education of EDUCATIONS) {
    if (form.education.includes(education)) params.append('education', education);
  }
  if (form.createdFrom) params.set('createdFrom', form.createdFrom);
  if (form.createdTo) params.set('createdTo', form.createdTo);
  if (form.lastLoginFrom) params.set('lastLoginFrom', form.lastLoginFrom);
  if (form.lastLoginTo) params.set('lastLoginTo', form.lastLoginTo);
  if (form.sortBy !== 'createdAt') params.set('sortBy', form.sortBy);
  if (form.sortDir !== 'desc') params.set('sortDir', form.sortDir);
  if (form.page > 1) params.set('page', String(form.page));
  if (form.pageSize !== DEFAULT_PAGE_SIZE) params.set('pageSize', String(form.pageSize));

  return params;
}

function isValidIsoDate(value: string): boolean {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  if (!match) return false;
  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const date = new Date(Date.UTC(year, month - 1, day));
  return date.getUTCFullYear() === year && date.getUTCMonth() === month - 1 && date.getUTCDate() === day;
}

function readAge(value: string, label: string, errors: Record<string, string>, key: string): number | null {
  if (!value.trim()) return null;
  if (!/^\d{1,3}$/.test(value.trim())) {
    errors[key] = `${label} must be a whole number between 0 and 120.`;
    return null;
  }
  const age = Number(value);
  if (age < 0 || age > 120) {
    errors[key] = `${label} must be a whole number between 0 and 120.`;
    return null;
  }
  return age;
}

/** Client-side checks that mirror the API's validation so obvious mistakes never reach the server. */
export function validateSearchForm(form: SearchForm): Record<string, string> {
  const errors: Record<string, string> = {};

  const minAge = readAge(form.minAge, 'Min age', errors, 'minAge');
  const maxAge = readAge(form.maxAge, 'Max age', errors, 'maxAge');
  if (minAge !== null && maxAge !== null && minAge > maxAge) {
    errors.maxAge = 'Max age must be greater than or equal to min age.';
  }

  if (form.location.trim().length > 200) {
    errors.location = 'Location must be 200 characters or fewer.';
  }

  if (form.createdFrom && !isValidIsoDate(form.createdFrom)) errors.createdFrom = 'Enter a valid date.';
  if (form.createdTo && !isValidIsoDate(form.createdTo)) errors.createdTo = 'Enter a valid date.';
  if (
    !errors.createdFrom &&
    !errors.createdTo &&
    form.createdFrom &&
    form.createdTo &&
    form.createdFrom > form.createdTo
  ) {
    errors.createdTo = 'Created To must be on or after Created From.';
  }

  if (form.lastLoginFrom && !isValidIsoDate(form.lastLoginFrom)) errors.lastLoginFrom = 'Enter a valid date.';
  if (form.lastLoginTo && !isValidIsoDate(form.lastLoginTo)) errors.lastLoginTo = 'Enter a valid date.';
  if (
    !errors.lastLoginFrom &&
    !errors.lastLoginTo &&
    form.lastLoginFrom &&
    form.lastLoginTo &&
    form.lastLoginFrom > form.lastLoginTo
  ) {
    errors.lastLoginTo = 'Last login To must be on or after Last login From.';
  }

  return errors;
}
