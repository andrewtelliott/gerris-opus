; Gerris highlight queries for the tsx grammar.
(identifier) @variable
(comment) @comment
(string) @string
(template_string) @string
(escape_sequence) @string.escape
(regex) @string.special
(number) @number
[(true) (false) (null) (undefined)] @constant
(this) @variable.builtin
(predefined_type) @type.builtin
(type_identifier) @type
(class_declaration name: (type_identifier) @type)
(interface_declaration name: (type_identifier) @type)
(type_alias_declaration name: (type_identifier) @type)
(enum_declaration name: (identifier) @type)
(function_declaration name: (identifier) @function)
(call_expression function: (identifier) @function)
(member_expression property: (property_identifier) @property)
(public_field_definition name: (property_identifier) @property)
["const" "let" "var" "function" "class" "return" "if" "else" "for" "while" "do" "switch" "case" "break" "continue" "try" "catch" "finally" "throw" "new" "import" "export" "from" "default" "async" "await" "yield" "typeof" "instanceof" "in" "of" "extends" "implements" "interface" "type" "enum" "namespace" "module" "declare" "abstract" "public" "private" "protected" "readonly" "as" "keyof" "is" "static"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[";" "," "."] @punctuation.delimiter
["=" "+" "-" "*" "/" "==" "===" "!=" "!==" "<" ">" "&&" "||" "=>" "?" ":"] @operator
(jsx_opening_element name: (identifier) @tag)
(jsx_closing_element name: (identifier) @tag)
(jsx_self_closing_element name: (identifier) @tag)
(jsx_attribute (property_identifier) @attribute)
