; Gerris highlight queries for the razor grammar (directives and embedded C#; markup tags are not covered).
(identifier) @variable
(comment) @comment
(html_comment) @comment
(string_literal) @string
(string_literal_content) @string
(razor_attribute_value) @string
(boolean_literal) @constant
(integer_literal) @number
(predefined_type) @type.builtin
(implicit_type) @type.builtin
(razor_html_attribute (razor_attribute_name) @attribute)
(razor_implicit_expression) @variable
(razor_page_directive) @keyword
(razor_model_directive) @keyword
(razor_using_directive) @keyword
(razor_if) @keyword
(razor_condition) @keyword
["@" "var" "if" "else" "foreach" "for" "while" "using" "return" "class" "namespace"] @keyword
