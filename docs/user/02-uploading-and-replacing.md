# Uploading, replacing and deleting

## Uploading

Admins upload, download and delete guidelines on the data model page of
[PlatformConfig](https://github.com/gaeco-ekkodale/PlatformConfig); every signed-in user can read
them. Before anything is stored the file is checked: which guideline it replaces, which
classifications it adds, changes and removes, which properties changed classifications lose, and
why it would be refused.

A guideline belongs to the package that brought it or to `admin`; only its owner replaces it. When
a package is uninstalled, its guideline stays and passes to the admin (archived); installing the
package again takes it back.

After the upload the content is published and the other services build their own view of it. For
a large guideline this takes noticeably longer than the upload; classifications that do not show
yet are usually still on their way.

## Replacing and deleting

A file with the `Identifier` of a stored guideline replaces it. If it no longer contains a
classification or property, the access rights on it go with it, and instances under it lose the
part of the model that described them. Adding classifications and properties is safe; removing or
renaming them is not, because the platform refers to them by identifier. Delete has the same
effect for the whole guideline, and there is no undo.

A second guideline next to the first is possible; both then show in the rights UI side by side.
Unless several models are wanted, replace rather than add.
