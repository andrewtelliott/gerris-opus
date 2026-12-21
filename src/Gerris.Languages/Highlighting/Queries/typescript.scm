; Gerris highlight queries for the typescript grammar.
(identifier) @variable
(comment) @comment
(string) @string
(template_string) @string
(escape_sequence) @string.escape
(regex) @string.special
(number) @number
[(true) (false) (null) (undefined)] @constant
[(this) (super)] @variable.builtin
(predefined_type) @type.builtin
(type_identifier) @type
(class_declaration name: (type_identifier) @type)
(interface_declaration name: (type_identifier) @type)
(type_alias_declaration name: (type_identifier) @type)
(enum_declaration name: (identifier) @type)
(new_expression constructor: (identifier) @type)
(extends_clause value: (identifier) @type)
(function_declaration name: (identifier) @function)
(call_expression function: (identifier) @function)
(member_expression property: (property_identifier) @property)
(public_field_definition name: (property_identifier) @property)
["abstract" "accessor" "as" "asserts" "async" "await" "break" "case" "catch" "class" "const" "continue"
 "debugger" "declare" "default" "delete" "do" "else" "enum" "export" "extends" "finally" "for" "from"
 "function" "get" "global" "if" "implements" "import" "in" "infer" "instanceof" "interface" "is" "keyof" "let"
 "module" "namespace" "new" "of" "override" "private" "protected" "public" "readonly" "require" "return"
 "satisfies" "set" "static" "switch" "throw" "try" "type" "typeof" "var" "void" "while" "with" "yield"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[";" "," "."] @punctuation.delimiter
["=" "+" "-" "*" "/" "==" "===" "!=" "!==" "<" ">" "&&" "||" "=>" "?" ":"] @operator
