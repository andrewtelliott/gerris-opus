; Gerris highlight queries for the javascript grammar.
(identifier) @variable
(comment) @comment
(string) @string
(template_string) @string
(escape_sequence) @string.escape
(regex) @string.special
(number) @number
[(true) (false) (null) (undefined)] @constant
[(this) (super)] @variable.builtin
(function_declaration name: (identifier) @function)
(class_declaration name: (identifier) @type)
(call_expression function: (identifier) @function)
(member_expression property: (property_identifier) @property)
(jsx_opening_element name: (identifier) @tag)
(jsx_closing_element name: (identifier) @tag)
(jsx_self_closing_element name: (identifier) @tag)
(jsx_attribute (property_identifier) @attribute)
["const" "let" "var" "function" "class" "return" "if" "else" "for" "while" "do" "switch" "case" "break" "continue" "try" "catch" "finally" "throw" "new" "import" "export" "from" "default" "async" "await" "yield" "typeof" "instanceof" "in" "of" "extends" "static"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[";" "," "."] @punctuation.delimiter
["=" "+" "-" "*" "/" "==" "===" "!=" "!==" "<" ">" "&&" "||" "=>" "?" ":"] @operator
