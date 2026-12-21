; Gerris highlight queries for the c-sharp grammar. Later patterns win where captures overlap.
(identifier) @variable
(comment) @comment
(string_literal) @string
(verbatim_string_literal) @string
(raw_string_literal) @string
(interpolated_string_expression) @string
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
(property_declaration name: (identifier) @property)
(member_access_expression name: (identifier) @property)
(modifier) @keyword
["class" "struct" "interface" "enum" "record" "namespace" "using" "new" "return" "if" "else"
 "for" "foreach" "while" "do" "switch" "case" "break" "continue" "try" "catch" "finally" "throw"
 "var" "async" "await" "static" "readonly" "const" "this" "base" "is" "as" "in" "out" "ref" "override" "virtual"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[";" "," "."] @punctuation.delimiter
["=>" "=" "+" "-" "*" "/" "??" "!" "==" "!=" "<" ">" "&&" "||"] @operator
