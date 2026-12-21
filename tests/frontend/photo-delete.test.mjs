// Owner photo deletion: frontend logic and source rules, without a browser, a server or a database.
// Runs the real frontend modules with Node's built-in test runner and TypeScript type stripping (no extra package):
//   node --experimental-strip-types --test tests/frontend/photo-delete.test.mjs
// These are offline checks only. The real behaviour of DELETE /api/photos/{id} (401/403/404/204, files, upload history,
// limits, concurrency, storage failures, local and S3) is tested by tests/harness/photo-delete-tests.cs.
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import {
  canDeletePhoto,
  canSendDelete,
  deleteConfirmText,
  deleteFailedText,
  deleteNetworkText,
  deleteOutcome,
} from '../../frontend/src/photoDelete.ts'
import { activityActions, getActionLabel } from '../../frontend/src/admin/activityActions.ts'

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const read = (file) => fs.readFileSync(path.join(repo, file), 'utf8')
const card = read('frontend/src/PhotoCard.tsx')

test('Delete is shown only to the owner (isOwner comes from the backend)', () => {
  assert.equal(canDeletePhoto({ isOwner: true }), true)
  assert.equal(canDeletePhoto({ isOwner: false }), false)
  // Anonymous visitors always get isOwner false from the backend, so they never see Delete either.
  const ownerBlock = card.slice(card.indexOf('{canDeletePhoto(photo) &&'))
  assert.ok(ownerBlock.length < card.length, 'the owner actions are inside the canDeletePhoto(photo) block')
  assert.ok(ownerBlock.indexOf('>\n                  Delete\n') > 0, 'the Delete button is inside that block')
  assert.equal(card.split('Delete\n').length - 1, 1, 'there is exactly one Delete button')
})

test('the request needs an explicit confirmation and is sent only once', () => {
  assert.equal(canSendDelete('idle'), false, 'clicking Delete alone sends nothing')
  assert.equal(canSendDelete('confirming'), true, 'only "Yes, delete" sends the request')
  assert.equal(canSendDelete('deleting'), false, 'no second request while the first one runs')
  // The card guards with the step and with a ref (a second click before React re-renders), and disables the buttons.
  assert.match(card, /if \(!canSendDelete\(deleteStep\) \|\| deleteRunning\.current\) \{\s*return\s*\}/)
  assert.match(card, /className="photo-danger-button" disabled=\{deleteStep === 'deleting'\} onClick=\{deleteOwnPhoto\}/)
  assert.match(card, /\{deleteStep === 'deleting' \? 'Deleting\.\.\.' : 'Yes, delete'\}/)
  assert.match(card, /onClick=\{\(\) => setDeleteStep\('confirming'\)\}|setDeleteStep\('confirming'\)/)
})

test('Cancel closes the confirmation without sending anything', () => {
  const cancel = card.slice(card.indexOf('photo-delete-confirm'), card.indexOf('Cancel', card.indexOf('photo-delete-confirm')))
  assert.match(cancel, /onClick=\{\(\) => setDeleteStep\('idle'\)\}/)
  assert.doesNotMatch(cancel.slice(cancel.lastIndexOf('<button')), /fetch|deleteOwnPhoto/)
})

test('the answer is handled: deleted (204, or 404 when it is already gone), session expired (401), failed (rest)', () => {
  assert.equal(deleteOutcome(204), 'deleted')
  assert.equal(deleteOutcome(404), 'deleted')
  assert.equal(deleteOutcome(401), 'sessionExpired')
  for (const status of [400, 403, 409, 500, 503]) assert.equal(deleteOutcome(status), 'failed', String(status))
  assert.match(card, /if \(outcome === 'sessionExpired'\) \{\s*onSessionExpired\(\)/)
  assert.match(card, /setDeleteError\(await readErrorMessage\(response, deleteFailedText\)\)/)
  // After success the card disappears and both lists load again (search moves to the new last page if needed).
  assert.match(card, /setDeleted\(true\)\s*onChanged\(\)/)
  assert.match(read('frontend/src/PhotoSearch.tsx'), /An edit or a delete can remove the only photo on the last page/)
  assert.match(read('frontend/src/GalleryPage.tsx'), /onChanged=\{refreshPhotos\}[\s\S]*onChanged=\{refreshPhotos\}/)
})

test('only the photo id is sent: no owner, no body, the normal endpoint, the session cookie', () => {
  const request = card.slice(card.indexOf("method: 'DELETE'") - 120, card.indexOf("method: 'DELETE'") + 80)
  // apiFetch (api.ts) adds credentials: 'include', so the browser sends the session cookie; nothing else is sent.
  assert.match(request, /apiFetch\(`\/api\/photos\/\$\{photo\.id\}`, \{ method: 'DELETE' \}\)/)
  assert.doesNotMatch(card, /\/api\/admin/)
  assert.doesNotMatch(request, /body:|ownerId|isOwner/)
})

test('the messages are short English text without technical details', () => {
  for (const message of [deleteConfirmText, deleteFailedText, deleteNetworkText]) {
    assert.ok(message.length > 10 && message.length < 120, message)
    assert.doesNotMatch(message, /exception|stack|token|http|sql|s3|minio/i, message)
  }
})

test('the admin activity log has a label for every backend action, including photo.delete', () => {
  const backend = read('backend/PhotoApp.Api/Activity/ActivityActions.cs')
  const values = [...backend.matchAll(/public const string \w+ = "([a-z_.]+)";/g)].map((m) => m[1])
  assert.ok(values.includes('photo.delete') && values.includes('admin.photos.delete'))
  for (const value of values.filter((v) => v.includes('.'))) assert.notEqual(getActionLabel(value), value, value)
  assert.equal(getActionLabel('photo.delete'), 'Delete own photo')
  assert.equal(new Set(activityActions.map((a) => a.value)).size, activityActions.length)
  assert.match(backend, /PhotoGallery, PhotoSearch, PhotoUpload, PhotoEdit, PhotoDelete,/)
})

test('backend: the owner endpoint, the unchanged admin endpoint and one shared delete service', () => {
  const photos = read('backend/PhotoApp.Api/Controllers/PhotosController.cs')
  const endpoint = photos.slice(photos.indexOf('[HttpDelete("{id:int}")]'), photos.indexOf('[HttpGet("{id:int}/image")]'))
  assert.match(endpoint, /\[LogActivity\(ActivityActions\.PhotoDelete, ActivityTargets\.Photo\)\]\s*\[Authorize\]/)
  assert.match(endpoint, /_userManager\.GetUserId\(User\)/, 'the user comes from the login token')
  assert.match(endpoint, /_photoDeleteService\.DeleteAsync\(id, userId\)/)
  assert.doesNotMatch(endpoint, /FromBody|OwnerId|IPhotoFileDeleter|S3|Local/, 'no request body, no owner from outside, no storage details')

  const admin = read('backend/PhotoApp.Api/Controllers/AdminController.cs')
  assert.match(admin, /\[Authorize\(Roles = AdminRole\)\]\s*public class AdminController/)
  assert.match(admin, /\[HttpDelete\("photos\/\{id:int\}"\)\]\s*\[LogActivity\(ActivityActions\.AdminPhotoDelete, ActivityTargets\.Photo\)\]\s*public async Task<IActionResult> DeletePhoto\(int id\)\s*\{\s*var result = await _invoker\.ExecuteAsync\(_commands\.DeletePhoto\(id\)\);/)

  const command = read('backend/PhotoApp.Api/Admin/Commands/DeletePhotoCommand.cs')
  assert.match(command, /public class DeletePhotoCommand : IAdminCommand/)
  assert.match(command, /_photoDeleteService\.DeleteAsAdminAsync\(_photoId\)/)
  assert.doesNotMatch(command, /ExecuteDelete|IPhotoFileDeleter|AppDbContext/, 'the command no longer has its own copy of the delete code')

  const service = read('backend/PhotoApp.Api/Photos/Services/PhotoDeleteService.cs')
  assert.equal(service.split('ExecuteDeleteAsync').length - 1, 2, 'links and photo row deleted in one place')
  assert.match(service, /FOR UPDATE/)
  assert.match(service, /await transaction\.CommitAsync\(\);\s*\}\s*\/\/ Old text-only photos have no files\./, 'files are deleted only after the commit')
  assert.match(service, /AnyAsync\(p => p\.StoredFilePath == storedFilePath\)/, 'shared files are kept')
  assert.doesNotMatch(service, /UploadHistor/, 'the upload history is never touched')
  assert.doesNotMatch(service, /S3PhotoStorage|LocalPhotoStorage|IAmazonS3|File\.Delete/, 'only IPhotoFileDeleter, no provider-specific code')
  assert.match(read('backend/PhotoApp.Api/Program.cs'), /AddScoped<PhotoDeleteService>\(\);/)
})
