# What a guideline decides

A guideline is the vocabulary of gaeco. It defines:

- **Classifications**: the kinds of object, such as building, floor, space, air handling unit.
- **Properties**: the fields a classification carries.
- **Property sets**: groups of properties, which decide grouping and order of fields in forms.

An instance can only have a classification a guideline declares, and an access right can only be
given on a property a guideline declares. How things may be connected is the ontology's part
([Ontology-Service](https://github.com/gaeco-ekkodale/Ontology-Service)).

## Files

A guideline is one `.guideline` file (JSON), written with the Guideline Editor rather than by
hand; the `$id`/`$values` wrappers of its serializer are part of the format. The guidelines gaeco
ships (IBPDI, IFC 4.3, Brick) are in the
[gaeco repository](https://github.com/gaeco-ekkodale/gaeco), e.g.
`demodata/models/ibpdi/IBPDI.guideline`. An app brings its own in its package
([app-boilerplate](https://github.com/gaeco-ekkodale/app-boilerplate)).
