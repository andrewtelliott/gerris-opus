; Gerris highlight queries for the c-sharp grammar. Later patterns win where captures overlap.
(identifier) @variable
(comment) @comment
(string_literal) @string
(verbatim_string_literal) @string
(raw_string_literal) @string
(interpolated_string_expression) @string
; Interpolation holes are code, not string text. Later patterns win, so this overrides the string span.
(interpolation) @variable
(character_literal) @string
(escape_sequence) @string.escape
(integer_literal) @number
(real_literal) @number
(boolean_literal) @constant
(null_literal) @constant
(predefined_type) @type.builtin
(class_declaration name: (identifier) @type)
(struct_declaration name: (identifier) @type)
(interface_declaration name: (identifier) @type)
(enum_declaration name: (identifier) @type)
(record_declaration name: (identifier) @type)
(attribute name: (identifier) @type)
(method_declaration name: (identifier) @function)
(invocation_expression function: (identifier) @function)
(invocation_expression function: (member_access_expression name: (identifier) @function))
((invocation_expression function: (identifier) @keyword) (#eq? @keyword "nameof"))
(property_declaration name: (identifier) @property)
(member_access_expression name: (identifier) @property)
; Type usages: declarations, base lists, generic arguments, casts and object creation.
(variable_declaration type: (identifier) @type)
(parameter type: (identifier) @type)
(property_declaration type: (identifier) @type)
(indexer_declaration type: (identifier) @type)
(method_declaration returns: (identifier) @type)
(local_function_statement type: (identifier) @type)
(delegate_declaration type: (identifier) @type)
(constructor_declaration name: (identifier) @type)
(cast_expression type: (identifier) @type)
(typeof_expression type: (identifier) @type)
(catch_declaration type: (identifier) @type)
(object_creation_expression type: (identifier) @type)
(base_list (identifier) @type)
(type_argument_list (identifier) @type)
(generic_name (identifier) @type)
(array_type type: (identifier) @type)
(nullable_type (identifier) @type)
(modifier) @keyword
["abstract" "add" "alias" "and" "as" "ascending" "async" "await" "base" "break" "case" "catch" "checked"
 "class" "const" "continue" "default" "delegate" "descending" "do" "else" "enum" "equals" "event" "explicit"
 "extern" "file" "finally" "fixed" "for" "foreach" "from" "get" "global" "goto" "group" "if" "implicit" "in"
 "init" "interface" "internal" "into" "is" "join" "let" "lock" "managed" "namespace" "new" "not" "notnull"
 "on" "operator" "or" "orderby" "out" "override" "params" "partial" "private" "protected" "public" "readonly"
 "record" "ref" "remove" "required" "return" "scoped" "sealed" "select" "set" "sizeof" "stackalloc" "static"
 "struct" "switch" "this" "throw" "try" "typeof" "unchecked" "unmanaged" "unsafe" "using" "var" "virtual"
 "volatile" "when" "where" "while" "with" "yield"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[";" "," "."] @punctuation.delimiter
["=>" "=" "+" "-" "*" "/" "??" "!" "==" "!=" "<" ">" "&&" "||"] @operator
